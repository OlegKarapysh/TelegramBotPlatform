using Microsoft.Extensions.Logging.Abstractions;
using TelegramBotPlatform.Application.Data;
using TelegramBotPlatform.Public.Bots;
using TelegramBotPlatform.Public.Data;

namespace TelegramBotPlatform.UnitTests;

/// <summary>
/// The migrator's decisions: which scripts are pending, which package is a rewrite of history, which is a
/// downgrade, and what happens to a batch when one store in it fails.
/// <para>
/// The engine is a fake here on purpose — what is under test is the sequencing, not whether SQL runs, and the
/// integration suite runs the same sequencing against a real engine.
/// </para>
/// </summary>
public sealed class StorageMigratorTests
{
    [Fact]
    public async Task A_bot_with_no_store_gets_one_built_from_version_one()
    {
        var catalog = new FakeBotStoreCatalog();
        var provider = new FakeBotStoreProvider();
        var migrator = Create(catalog, provider);

        var created = await migrator.EnsureStore(7, 500, "counter", Scripts(1, 2), TestContext.Current.CancellationToken);

        Assert.True(created.IsSuccess);
        Assert.Equal(2, provider.Applied.Count);
        Assert.Equal(2, catalog.Stored.Values.Single().Version);
    }

    [Fact]
    public async Task A_behavior_with_no_scripts_is_never_given_a_store()
    {
        var catalog = new FakeBotStoreCatalog();
        var provider = new FakeBotStoreProvider();
        var migrator = Create(catalog, provider);

        var ensured = await migrator.EnsureStore(7, 500, "echo", [], TestContext.Current.CancellationToken);

        Assert.True(ensured.IsSuccess);
        Assert.Empty(catalog.Stored);
        Assert.Equal(0, provider.SessionsOpened);
    }

    [Fact]
    public async Task Only_the_unapplied_tail_of_a_sequence_is_run()
    {
        var catalog = new FakeBotStoreCatalog();
        var provider = new FakeBotStoreProvider();
        var migrator = Create(catalog, provider);
        var store = await SeedStore(catalog, provider, telegramBotId: 500, appliedThrough: 1);

        var upgraded = await migrator.UpgradeFleet(
            Sequences("counter", Scripts(1, 2, 3)), [Bot(7, 500, "counter")], TestContext.Current.CancellationToken);

        Assert.True(upgraded.IsSuccess);
        Assert.Equal([$"{store.SchemaName}@2", $"{store.SchemaName}@3"], provider.Applied);
        Assert.Equal(new UpgradeOutcome(StoresUpgraded: 1, StoresCreated: 0), upgraded.Value);
    }

    [Fact]
    public async Task A_store_already_at_the_highest_version_is_left_alone()
    {
        var catalog = new FakeBotStoreCatalog();
        var provider = new FakeBotStoreProvider();
        var migrator = Create(catalog, provider);
        await SeedStore(catalog, provider, telegramBotId: 500, appliedThrough: 2);

        var upgraded = await migrator.UpgradeFleet(
            Sequences("counter", Scripts(1, 2)), [Bot(7, 500, "counter")], TestContext.Current.CancellationToken);

        Assert.True(upgraded.IsSuccess);
        Assert.Empty(provider.Applied);
        Assert.True(upgraded.Value.TouchedNothing);
    }

    [Fact]
    public async Task A_package_with_no_scripts_takes_no_lock_and_touches_no_store()
    {
        var catalog = new FakeBotStoreCatalog();
        var provider = new FakeBotStoreProvider();
        var migrator = Create(catalog, provider);

        var upgraded = await migrator.UpgradeFleet(
            Sequences("counter", []), [Bot(7, 500, "counter")], TestContext.Current.CancellationToken);

        // Short-circuited before the transaction: taking the lock would serialise every scriptless replacement
        // behind every upgrade for nothing.
        Assert.True(upgraded.IsSuccess);
        Assert.Equal(0, provider.SessionsOpened);
        Assert.True(upgraded.Value.TouchedNothing);
    }

    [Fact]
    public async Task A_package_that_changed_an_applied_script_is_refused_naming_it()
    {
        var catalog = new FakeBotStoreCatalog();
        var provider = new FakeBotStoreProvider();
        var migrator = Create(catalog, provider);
        await SeedStore(catalog, provider, telegramBotId: 500, appliedThrough: 1);

        var upgraded = await migrator.UpgradeFleet(
            Sequences("counter", [new StorageScript(1, "v1", "SELECT 'rewritten';")]),
            [Bot(7, 500, "counter")],
            TestContext.Current.CancellationToken);

        var refusal = Assert.IsType<ScriptHistoryRewrittenError>(upgraded.Errors[0]);
        Assert.Equal("v1", refusal.Script);
        Assert.Empty(provider.Applied);
    }

    [Fact]
    public async Task A_package_that_dropped_an_applied_script_is_refused_as_a_rewrite()
    {
        var catalog = new FakeBotStoreCatalog();
        var provider = new FakeBotStoreProvider();
        var migrator = Create(catalog, provider);
        await SeedStore(catalog, provider, telegramBotId: 500, appliedThrough: 2);
        provider.History.Single().Value.RemoveAt(0);
        provider.History.Single().Value.Add(new AppliedScript(3, "v3", "unknown-checksum"));

        var upgraded = await migrator.UpgradeFleet(
            Sequences("counter", Scripts(1, 2)), [Bot(7, 500, "counter")], TestContext.Current.CancellationToken);

        Assert.True(upgraded.IsFailed);
        Assert.IsType<ScriptDowngradeError>(upgraded.Errors[0]);
    }

    [Fact]
    public async Task A_package_behind_a_store_is_refused_as_a_downgrade()
    {
        var catalog = new FakeBotStoreCatalog();
        var provider = new FakeBotStoreProvider();
        var migrator = Create(catalog, provider);
        await SeedStore(catalog, provider, telegramBotId: 500, appliedThrough: 3);

        var upgraded = await migrator.UpgradeFleet(
            Sequences("counter", Scripts(1, 2)), [Bot(7, 500, "counter")], TestContext.Current.CancellationToken);

        var refusal = Assert.IsType<ScriptDowngradeError>(upgraded.Errors[0]);
        Assert.Equal(2, refusal.PackageVersion);
        Assert.Equal(3, refusal.StoreVersion);
    }

    [Fact]
    public async Task A_fleet_upgrade_runs_every_store_in_one_transaction()
    {
        var catalog = new FakeBotStoreCatalog();
        var provider = new FakeBotStoreProvider();
        var migrator = Create(catalog, provider);
        await SeedStore(catalog, provider, telegramBotId: 500, appliedThrough: 1);
        await SeedStore(catalog, provider, telegramBotId: 501, appliedThrough: 1, botId: 8);

        var upgraded = await migrator.UpgradeFleet(
            Sequences("counter", Scripts(1, 2)),
            [Bot(7, 500, "counter"), Bot(8, 501, "counter")],
            TestContext.Current.CancellationToken);

        // One session and one commit for both stores: that is what makes "all or none" the database's
        // guarantee rather than a compensation routine that must itself be right under partial failure.
        Assert.Equal(2, upgraded.Value.StoresUpgraded);
        Assert.Equal(1, provider.SessionsOpened);
        Assert.Equal(1, provider.Commits);
    }

    [Fact]
    public async Task A_fleet_upgrade_creates_the_missing_stores_in_the_same_transaction_as_the_rest()
    {
        var catalog = new FakeBotStoreCatalog();
        var provider = new FakeBotStoreProvider();
        var migrator = Create(catalog, provider);
        await SeedStore(catalog, provider, telegramBotId: 500, appliedThrough: 1);

        var upgraded = await migrator.UpgradeFleet(
            Sequences("counter", Scripts(1, 2)),
            [Bot(7, 500, "counter"), Bot(8, 501, "counter")],
            TestContext.Current.CancellationToken);

        // Bot 8 has no store, so its sequence runs from the beginning — inside the same batch that advanced
        // bot 7. Two transactions here would mean a failure in the second could leave the first committed.
        Assert.Equal(new UpgradeOutcome(StoresUpgraded: 1, StoresCreated: 1), upgraded.Value);
        Assert.Equal(1, provider.SessionsOpened);
        Assert.Equal(1, provider.Commits);
    }

    [Fact]
    public async Task One_store_whose_script_fails_leaves_nothing_committed()
    {
        var catalog = new FakeBotStoreCatalog();
        var provider = new FakeBotStoreProvider();
        var migrator = Create(catalog, provider);
        await SeedStore(catalog, provider, telegramBotId: 500, appliedThrough: 1);
        await SeedStore(catalog, provider, telegramBotId: 501, appliedThrough: 1, botId: 8);
        provider.FailAtVersion = 2;

        var upgraded = await migrator.UpgradeFleet(
            Sequences("counter", Scripts(1, 2)),
            [Bot(7, 500, "counter"), Bot(8, 501, "counter")],
            TestContext.Current.CancellationToken);

        Assert.IsType<StoreUpgradeFailedError>(upgraded.Errors[0]);
        Assert.Equal(0, provider.Commits);
        Assert.All(catalog.Stored.Values, store => Assert.Equal(1, store.Version));
    }

    [Fact]
    public async Task A_failed_creation_during_a_fleet_upgrade_leaves_no_catalog_row_behind()
    {
        var catalog = new FakeBotStoreCatalog();
        var provider = new FakeBotStoreProvider();
        var migrator = Create(catalog, provider);
        provider.FailAtVersion = 1;

        var upgraded = await migrator.UpgradeFleet(
            Sequences("counter", Scripts(1)), [Bot(8, 501, "counter")], TestContext.Current.CancellationToken);

        // The catalog is an EF write and cannot join the store transaction, so a rolled-back creation has to
        // take its own row back out by hand. A row pointing at a schema that was never committed is exactly
        // the partially applied store FR-018 forbids.
        Assert.True(upgraded.IsFailed);
        Assert.Empty(catalog.Stored);
        Assert.Equal(0, provider.Commits);
    }

    [Fact]
    public async Task A_failed_creation_during_registration_leaves_no_catalog_row_behind()
    {
        var catalog = new FakeBotStoreCatalog();
        var provider = new FakeBotStoreProvider();
        var migrator = Create(catalog, provider);
        provider.FailAtVersion = 1;

        var created = await migrator.EnsureStore(7, 500, "counter", Scripts(1), TestContext.Current.CancellationToken);

        Assert.True(created.IsFailed);
        Assert.Empty(catalog.Stored);
    }

    [Fact]
    public async Task A_re_registered_bot_reattaches_to_the_store_it_already_had()
    {
        var catalog = new FakeBotStoreCatalog();
        var provider = new FakeBotStoreProvider();
        var migrator = Create(catalog, provider);
        var store = await SeedStore(catalog, provider, telegramBotId: 500, appliedThrough: 1, botId: 7);
        await catalog.Detach(7, TestContext.Current.CancellationToken);

        // A new registry id, as removal and re-registration produce — the reason the store is keyed on the
        // Telegram id and not on this one.
        var ensured = await migrator.EnsureStore(99, 500, "counter", Scripts(1), TestContext.Current.CancellationToken);

        Assert.True(ensured.IsSuccess);
        Assert.Equal(99, catalog.Stored[store.Id].BotId);
        Assert.Single(catalog.Stored);
    }

    [Fact]
    public async Task An_invalid_sequence_is_refused_before_any_store_is_touched()
    {
        var catalog = new FakeBotStoreCatalog();
        var provider = new FakeBotStoreProvider();
        var migrator = Create(catalog, provider);

        var ensured = await migrator.EnsureStore(
            7, 500, "counter", [new StorageScript(2, "gap", "SELECT 1;")], TestContext.Current.CancellationToken);

        Assert.IsType<InvalidScriptSequenceError>(ensured.Errors[0]);
        Assert.Equal(0, provider.SessionsOpened);
    }

    // --- Helpers ------------------------------------------------------------------------------------

    private static StorageMigrator Create(FakeBotStoreCatalog catalog, FakeBotStoreProvider provider) =>
        new(catalog, provider, Limits(), NullLogger<StorageMigrator>.Instance);

    private static DataLimits Limits() => new(
        StatementTimeout: TimeSpan.FromSeconds(5),
        MaxRows: 1000,
        MaxConnectionsPerBot: 4,
        MaxStoreBytes: 1024 * 1024,
        UpgradeBudget: TimeSpan.FromMinutes(2),
        RegistrationTimeout: TimeSpan.FromSeconds(30));

    private static StorageScript[] Scripts(params int[] versions) =>
        versions.Select(version => new StorageScript(version, $"v{version}", $"SELECT {version};")).ToArray();

    private static Dictionary<string, IReadOnlyList<StorageScript>> Sequences(
        string behaviorKey, IReadOnlyList<StorageScript> scripts) =>
        new(StringComparer.Ordinal) { [behaviorKey] = scripts };

    private static BotRegistration Bot(long id, long telegramBotId, string behaviorKey) =>
        new(id, telegramBotId, $"bot{id}", $"Bot {id}", behaviorKey, BotStatus.Active, DateTime.UtcNow, DateTime.UtcNow);

    /// <summary>A store that already exists and has already run its first <paramref name="appliedThrough"/> scripts.</summary>
    private static async Task<BotStoreRecord> SeedStore(
        FakeBotStoreCatalog catalog,
        FakeBotStoreProvider provider,
        long telegramBotId,
        int appliedThrough,
        long botId = 7)
    {
        var names = provider.NewStore();
        var record = await catalog.Add(telegramBotId, "counter", botId, names.SchemaName, names.RoleName);

        provider.History[names.SchemaName] = Scripts(Enumerable.Range(1, appliedThrough).ToArray())
            .Select(script => new AppliedScript(script.Version, script.Name, ScriptSequence.Checksum(script)))
            .ToList();

        await catalog.SetVersion(record.Id, appliedThrough);

        return catalog.Stored[record.Id];
    }
}