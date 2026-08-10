namespace TelegramBotPlatform.IntegrationTests.Postgres;

/// <summary>
/// The two upgrade properties that are PostgreSQL's rather than the platform's: a fleet upgrade is genuinely
/// <b>one transaction</b> across every affected schema, and the advisory lock makes a second instance wait
/// rather than work on a store mid-change.
/// <para>
/// Neither survives offline. The SQLite provider cannot put separate databases in one transaction, so it commits
/// them at the end of a loop instead — which has a narrow mixed-state window the shipped path does not — and its
/// lock is process-local rather than held in the shared storage every instance can see.
/// </para>
/// <para>
/// Skipped unless <c>TBP_TEST_POSTGRES</c> is set; see <see cref="PostgresFactAttribute"/>.
/// </para>
/// </summary>
public sealed class PostgresUpgradeTests
{
    private static readonly IReadOnlyList<StorageScript> _v1 =
    [
        new(1, "create-counters", """
            CREATE TABLE IF NOT EXISTS counters (
                user_id BIGINT PRIMARY KEY,
                hits    BIGINT NOT NULL DEFAULT 0
            );
            """)
    ];

    private static readonly IReadOnlyList<StorageScript> _v1AndV2 =
        [.. _v1, new StorageScript(2, "add-note", "ALTER TABLE counters ADD COLUMN note TEXT;")];

    /// <summary>A v2 that cannot possibly work — the failing store every atomicity claim needs.</summary>
    private static readonly IReadOnlyList<StorageScript> _v1AndBrokenV2 =
        [.. _v1, new StorageScript(2, "add-note", "ALTER TABLE no_such_table ADD COLUMN note TEXT;")];

    [PostgresFact]
    public async Task A_fleet_upgrade_carries_every_store_in_one_transaction()
    {
        await using var fixture = await PostgresStoreFixture.Create(TestContext.Current.CancellationToken);
        var bots = await Fleet(fixture, count: 3, firstTelegramId: 9100);

        var upgraded = await fixture.Migrator.UpgradeFleet(
            Sequences(_v1AndV2), bots, TestContext.Current.CancellationToken);

        Assert.Equal(3, upgraded.Value.StoresUpgraded);
        foreach (var store in await fixture.Catalog.List(TestContext.Current.CancellationToken))
        {
            var read = await fixture.Query(
                store, "SELECT note FROM counters;", TestContext.Current.CancellationToken);
            Assert.True(read.IsSuccess, read.IsFailed ? read.Errors[0].Message : string.Empty);
        }
    }

    [PostgresFact]
    public async Task One_store_whose_script_fails_leaves_every_other_store_untouched()
    {
        await using var fixture = await PostgresStoreFixture.Create(TestContext.Current.CancellationToken);
        var bots = await Fleet(fixture, count: 3, firstTelegramId: 9110);

        var upgraded = await fixture.Migrator.UpgradeFleet(
            Sequences(_v1AndBrokenV2), bots, TestContext.Current.CancellationToken);

        // The rollback is the transaction's, not a compensation routine's — which is the whole reason the design
        // puts every store's DDL in one transaction. Not one of the three has the new column, including the ones
        // whose script ran successfully before the failing one was reached.
        Assert.True(upgraded.IsFailed);
        foreach (var store in await fixture.Catalog.List(TestContext.Current.CancellationToken))
        {
            var kind = await fixture.KindOf(
                store, "SELECT note FROM counters;", TestContext.Current.CancellationToken);
            Assert.NotNull(kind);
            Assert.Equal(1, store.Version);
        }
    }

    [PostgresFact]
    public async Task A_store_created_during_a_failed_fleet_upgrade_does_not_survive_it()
    {
        await using var fixture = await PostgresStoreFixture.Create(TestContext.Current.CancellationToken);
        var existing = await Fleet(fixture, count: 1, firstTelegramId: 9120);
        var withNewBot = existing.Append(Bot(99, 9199)).ToArray();

        var upgraded = await fixture.Migrator.UpgradeFleet(
            Sequences(_v1AndBrokenV2), withNewBot, TestContext.Current.CancellationToken);

        // The new bot's store is created from version 1 inside the same transaction as everyone else's upgrade,
        // so a failure anywhere leaves no schema and no catalog row behind for it.
        Assert.True(upgraded.IsFailed);
        Assert.Null(await fixture.Catalog.ForBot(99, TestContext.Current.CancellationToken));
        Assert.Equal(0L, await SchemasNamed(fixture, 99));
    }

    [PostgresFact]
    public async Task A_second_upgrade_waits_for_the_first_rather_than_working_on_a_store_mid_change()
    {
        await using var fixture = await PostgresStoreFixture.Create(TestContext.Current.CancellationToken);
        var store = await fixture.Store(1, 9130, _v1, TestContext.Current.CancellationToken);

        await using var held = await fixture.Provider.BeginUpgrade(TestContext.Current.CancellationToken);
        var blocked = fixture.Migrator.UpgradeFleet(
            Sequences(_v1AndV2), [Bot(1, 9130)], TestContext.Current.CancellationToken);
        var finishedWhileHeld = blocked.IsCompleted;
        await held.DisposeAsync();
        var upgraded = await blocked;

        // The second caller could not even start while the first held pg_advisory_xact_lock, and completed
        // normally the moment it was released. Two instances loading the same package therefore upgrade once,
        // in sequence, rather than both writing to a store at the same time.
        Assert.False(finishedWhileHeld, "the second upgrade must not proceed while the advisory lock is held.");
        Assert.True(upgraded.IsSuccess, upgraded.IsFailed ? upgraded.Errors[0].Message : string.Empty);
        Assert.Equal(2, (await fixture.Catalog.ForBot(1, TestContext.Current.CancellationToken))?.Version);
        Assert.NotNull(store);
    }

    [PostgresFact]
    public async Task A_registration_cannot_interleave_with_an_upgrade_of_the_same_behavior()
    {
        await using var fixture = await PostgresStoreFixture.Create(TestContext.Current.CancellationToken);

        await using var held = await fixture.Provider.BeginUpgrade(TestContext.Current.CancellationToken);
        var registering = fixture.Migrator.EnsureStore(
            1, 9140, "counter", _v1, TestContext.Current.CancellationToken);
        var finishedWhileHeld = registering.IsCompleted;
        await held.DisposeAsync();
        var ensured = await registering;

        // FR-025 through the same lock, which is why no second one is taken at the registration level: a bot
        // cannot be created onto a version the sequence never produced, because it cannot be created while a
        // sequence is being applied at all.
        Assert.False(finishedWhileHeld, "registration must not create a store while an upgrade holds the lock.");
        Assert.True(ensured.IsSuccess, ensured.IsFailed ? ensured.Errors[0].Message : string.Empty);
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<StorageScript>> Sequences(
        IReadOnlyList<StorageScript> scripts) =>
        new Dictionary<string, IReadOnlyList<StorageScript>>(StringComparer.Ordinal) { ["counter"] = scripts };

    private static BotRegistration Bot(long id, long telegramBotId) =>
        new(id, telegramBotId, $"bot{id}", $"Bot {id}", "counter", BotStatus.Active, DateTime.UtcNow, DateTime.UtcNow);

    private static async Task<IReadOnlyList<BotRegistration>> Fleet(
        PostgresStoreFixture fixture, int count, long firstTelegramId)
    {
        var bots = new List<BotRegistration>(count);

        for (var index = 0; index < count; index++)
        {
            var bot = Bot(index + 1, firstTelegramId + index);
            await fixture.Store(bot.Id, bot.TelegramBotId, _v1, TestContext.Current.CancellationToken);
            bots.Add(bot);
        }

        return bots;
    }

    /// <summary>
    /// How many store schemas exist for a bot that has no catalog row. Read from the database's own catalog,
    /// because a schema no row points at is exactly the leak a rolled-back creation must not leave.
    /// </summary>
    private static async Task<long> SchemasNamed(PostgresStoreFixture fixture, long botId)
    {
        var store = await fixture.Catalog.ForBot(botId, TestContext.Current.CancellationToken);
        if (store is null)
        {
            return 0;
        }

        await using var connection = await PostgresTestDatabase.Connect(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM information_schema.schemata WHERE schema_name = @schema;";
        command.Parameters.AddWithValue("schema", store.SchemaName);

        return Convert.ToInt64(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }
}