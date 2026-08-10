using TelegramBotPlatform.Persistence;

namespace TelegramBotPlatform.IntegrationTests.Postgres;

/// <summary>
/// The isolation <b>mechanism that ships</b>, against a real PostgreSQL: a per-store role that owns nothing,
/// may only reach its own schema, has no <c>CREATE</c>, and is explicitly revoked from the platform's own.
/// <para>
/// The offline suite proves the same <em>properties</em> — one bot cannot read another's, the platform's tables
/// are unreachable — but it proves them because each store is a separate SQLite database that is never
/// attached. That is a different mechanism from the one in production, and a design that quietly stopped
/// setting <c>SET ROLE</c> would still pass offline. These tests are what would fail.
/// </para>
/// <para>
/// Skipped unless <c>TBP_TEST_POSTGRES</c> is set; see <see cref="PostgresFactAttribute"/>.
/// </para>
/// </summary>
public sealed class PostgresIsolationTests
{
    private static readonly IReadOnlyList<StorageScript> _scripts =
    [
        new(1, "create-counters", """
            CREATE TABLE IF NOT EXISTS counters (
                user_id BIGINT PRIMARY KEY,
                hits    BIGINT NOT NULL DEFAULT 0
            );
            """)
    ];

    [PostgresFact]
    public async Task A_bots_own_store_is_reachable_and_writable()
    {
        await using var fixture = await PostgresStoreFixture.Create(TestContext.Current.CancellationToken);
        var store = await fixture.Store(1, 9001, _scripts, TestContext.Current.CancellationToken);

        var read = await fixture.Query(store, "SELECT count(*) AS n FROM counters;", TestContext.Current.CancellationToken);

        // Guards every negative below: the role really can do its own work, so a refusal elsewhere is the
        // boundary holding rather than the role being broken.
        Assert.True(read.IsSuccess, read.IsFailed ? read.Errors[0].Message : string.Empty);
        Assert.Equal(0L, read.Value[0].Get<long>("n"));
    }

    [PostgresFact]
    public async Task A_statement_naming_another_bots_schema_is_refused_by_privilege()
    {
        await using var fixture = await PostgresStoreFixture.Create(TestContext.Current.CancellationToken);
        var first = await fixture.Store(1, 9002, _scripts, TestContext.Current.CancellationToken);
        var second = await fixture.Store(2, 9003, _scripts, TestContext.Current.CancellationToken);

        var kind = await fixture.KindOf(
            second, $"SELECT * FROM \"{first.SchemaName}\".counters;", TestContext.Current.CancellationToken);

        // Named correctly and still refused — and classified as a boundary breach rather than a broken
        // statement, which is what puts the FR-014 warning in the operator's log.
        Assert.Equal(StoreFailureKind.OutOfBounds, kind);
    }

    [PostgresFact]
    public async Task A_statement_reaching_for_the_platform_schema_is_refused_by_privilege()
    {
        await using var fixture = await PostgresStoreFixture.Create(TestContext.Current.CancellationToken);
        var store = await fixture.Store(1, 9004, _scripts, TestContext.Current.CancellationToken);

        var registry = await fixture.KindOf(
            store,
            $"SELECT * FROM \"{PlatformDbContext.Schema}\".\"Bots\";",
            TestContext.Current.CancellationToken);
        var keyRing = await fixture.KindOf(
            store,
            $"SELECT * FROM \"{PlatformDbContext.Schema}\".\"DataProtectionKeys\";",
            TestContext.Current.CancellationToken);

        // The bot registry and the key ring — the two tables the platform's token encryption would be pointless
        // without.
        Assert.Equal(StoreFailureKind.OutOfBounds, registry);
        Assert.Equal(StoreFailureKind.OutOfBounds, keyRing);
    }

    [PostgresFact]
    public async Task A_shape_changing_statement_at_runtime_is_refused_and_the_store_is_unchanged()
    {
        await using var fixture = await PostgresStoreFixture.Create(TestContext.Current.CancellationToken);
        var store = await fixture.Store(1, 9005, _scripts, TestContext.Current.CancellationToken);

        var kind = await fixture.KindOf(
            store, "ALTER TABLE counters ADD COLUMN sneaked TEXT;", TestContext.Current.CancellationToken);

        // FR-009, and the one property no in-process engine can show: SQLite has no per-connection privilege to
        // withhold, so offline this statement simply succeeds. Here the role has no rights over a table it does
        // not own, so the shape stays whatever the script sequence made it — and the recorded version keeps
        // describing the store.
        Assert.Equal(StoreFailureKind.OutOfBounds, kind);
        var read = await fixture.Query(store, "SELECT * FROM counters;", TestContext.Current.CancellationToken);
        Assert.True(read.IsSuccess);
        Assert.DoesNotContain("sneaked", read.Value.Columns);
    }

    [PostgresFact]
    public async Task Creating_a_table_at_runtime_is_refused()
    {
        await using var fixture = await PostgresStoreFixture.Create(TestContext.Current.CancellationToken);
        var store = await fixture.Store(1, 9006, _scripts, TestContext.Current.CancellationToken);

        var kind = await fixture.KindOf(
            store, "CREATE TABLE smuggled (x INT);", TestContext.Current.CancellationToken);

        // No CREATE on its own schema either: the script sequence is the only thing that may define shape, or
        // the version recorded against a store stops meaning anything.
        Assert.Equal(StoreFailureKind.OutOfBounds, kind);
    }

    [PostgresFact]
    public async Task A_refused_statement_leaves_the_bots_own_store_usable()
    {
        await using var fixture = await PostgresStoreFixture.Create(TestContext.Current.CancellationToken);
        var store = await fixture.Store(1, 9007, _scripts, TestContext.Current.CancellationToken);
        await fixture.KindOf(
            store, $"SELECT * FROM \"{PlatformDbContext.Schema}\".\"Bots\";", TestContext.Current.CancellationToken);

        var read = await fixture.Query(store, "SELECT count(*) AS n FROM counters;", TestContext.Current.CancellationToken);

        Assert.True(read.IsSuccess, read.IsFailed ? read.Errors[0].Message : string.Empty);
    }

    [PostgresFact]
    public async Task Destroying_a_store_takes_its_role_with_it()
    {
        await using var fixture = await PostgresStoreFixture.Create(TestContext.Current.CancellationToken);
        var store = await fixture.Store(1, 9008, _scripts, TestContext.Current.CancellationToken);

        await using (var session = await fixture.Provider.BeginUpgrade(TestContext.Current.CancellationToken))
        {
            await session.DropStore(store.SchemaName, store.RoleName, TestContext.Current.CancellationToken);
            await session.Commit(TestContext.Current.CancellationToken);
        }

        // A role left behind after its schema is gone is a slow leak in a shared cluster's global catalog, and
        // one that only shows up after thousands of bots have come and gone.
        await using var connection = await PostgresTestDatabase.Connect(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM pg_roles WHERE rolname = @role;";
        command.Parameters.AddWithValue("role", store.RoleName);
        Assert.Equal(0L, Convert.ToInt64(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken)));
    }
}