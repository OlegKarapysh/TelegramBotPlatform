using Microsoft.Extensions.Logging.Abstractions;
using TelegramBotPlatform.Infrastructure.Data;

namespace TelegramBotPlatform.IntegrationTests.Postgres;

/// <summary>
/// One or more real bot stores on a real PostgreSQL, created through the production provider and migrator, and
/// dropped again on disposal.
/// <para>
/// The catalog is a dictionary rather than a second database: what these tests are about is what a
/// <em>connection</em> can reach and whether a fleet upgrade is one transaction, and the catalog is not
/// involved in either. Everything that <b>is</b> involved — the provider, the roles, the advisory lock, the
/// migrator's sequencing — is production code.
/// </para>
/// </summary>
internal sealed class PostgresStoreFixture : IAsyncDisposable
{
    private readonly List<BotStoreRecord> _created = [];

    private PostgresStoreFixture(PostgresBotStoreProvider provider, InMemoryStoreCatalog catalog)
    {
        Provider = provider;
        Catalog = catalog;
        Migrator = new StorageMigrator(catalog, provider, Limits, NullLogger<StorageMigrator>.Instance);
    }

    public static DataLimits Limits { get; } = new(
        StatementTimeout: TimeSpan.FromSeconds(5),
        MaxRows: 1000,
        MaxConnectionsPerBot: 4,
        MaxStoreBytes: 256L * 1024 * 1024,
        UpgradeBudget: TimeSpan.FromSeconds(30),
        RegistrationTimeout: TimeSpan.FromSeconds(30));

    public PostgresBotStoreProvider Provider { get; }

    public InMemoryStoreCatalog Catalog { get; }

    public StorageMigrator Migrator { get; }

    public static async Task<PostgresStoreFixture> Create(CancellationToken cancellationToken)
    {
        await PostgresTestDatabase.EnsurePlatformSchema(cancellationToken);

        return new PostgresStoreFixture(PostgresTestDatabase.Provider(), new InMemoryStoreCatalog());
    }

    /// <summary>Gives one bot a store through the production registration path and returns it.</summary>
    public async Task<BotStoreRecord> Store(
        long botId, long telegramBotId, IReadOnlyList<StorageScript> scripts, CancellationToken cancellationToken)
    {
        var ensured = await Migrator.EnsureStore(botId, telegramBotId, "counter", scripts, cancellationToken);
        Assert.True(ensured.IsSuccess, ensured.IsFailed ? ensured.Errors[0].Message : string.Empty);

        var store = await Catalog.ForBot(botId, cancellationToken);
        Assert.NotNull(store);
        _created.Add(store);

        return store;
    }

    /// <summary>Runs one statement as the bot would, through the production policy service.</summary>
    public async Task<Result<DataRows>> Query(
        BotStoreRecord store, string statement, CancellationToken cancellationToken)
    {
        await using var session = await Provider.OpenSession(store.SchemaName, store.RoleName, cancellationToken);

        try
        {
            var rows = await session.Query(
                statement, new Dictionary<string, object?>(), Limits.StatementTimeout, Limits.MaxRows, cancellationToken);

            return Result.Ok(rows);
        }
        catch (StoreFailureException failure)
        {
            return Result.Fail(new Error(failure.Message).WithMetadata("kind", failure.Kind));
        }
    }

    /// <summary>The failure kind a statement produced, or null if it succeeded — the classification FR-012 turns on.</summary>
    public async Task<StoreFailureKind?> KindOf(
        BotStoreRecord store, string statement, CancellationToken cancellationToken)
    {
        var result = await Query(store, statement, cancellationToken);

        return result.IsSuccess ? null : (StoreFailureKind)result.Errors[0].Metadata["kind"];
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var store in _created)
        {
            try
            {
                await using var session = await Provider.BeginUpgrade(CancellationToken.None);
                await session.DropStore(store.SchemaName, store.RoleName, CancellationToken.None);
                await session.Commit(CancellationToken.None);
            }
            catch (Exception)
            {
                // A store a test already destroyed, or a database that went away. Leftovers in a developer's
                // scratch database are never a reason to fail a test that has made its point.
            }
        }

        await Provider.DisposeAsync();
    }
}

/// <summary>
/// The store index in a dictionary. A hand-written fake for a collaborator that is not under test, which is
/// this repository's convention — never a mocking library.
/// </summary>
internal sealed class InMemoryStoreCatalog : IBotStoreCatalog
{
    private readonly Lock _gate = new();
    private readonly Dictionary<long, BotStoreRecord> _stored = [];

    private long _nextId = 1;

    public Task<IReadOnlyList<BotStoreRecord>> List(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<BotStoreRecord>>(_stored.Values.ToArray());
        }
    }

    public Task<BotStoreRecord?> ForBot(long botId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_stored.Values.SingleOrDefault(store => store.BotId == botId));
        }
    }

    public Task<BotStoreRecord?> Find(
        long telegramBotId, string behaviorKey, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_stored.Values.SingleOrDefault(store =>
                store.TelegramBotId == telegramBotId && store.BehaviorKey == behaviorKey));
        }
    }

    public Task<BotStoreRecord> Add(
        long telegramBotId,
        string behaviorKey,
        long botId,
        string schemaName,
        string roleName,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var record = new BotStoreRecord(
                _nextId++, telegramBotId, behaviorKey, botId, schemaName, roleName, 0, null, null);
            _stored[record.Id] = record;

            return Task.FromResult(record);
        }
    }

    public Task Attach(long storeId, long botId, CancellationToken cancellationToken = default) =>
        Update(storeId, store => store with { BotId = botId });

    public Task Detach(long botId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            foreach (var store in _stored.Values.Where(store => store.BotId == botId).ToArray())
            {
                _stored[store.Id] = store with { BotId = null };
            }
        }

        return Task.CompletedTask;
    }

    public Task SetVersion(long storeId, int version, CancellationToken cancellationToken = default) =>
        Update(storeId, store => store with { Version = version });

    public Task SetFootprint(
        long storeId, long bytes, DateTime measuredAt, CancellationToken cancellationToken = default) =>
        Update(storeId, store => store with { Bytes = bytes, MeasuredAt = measuredAt });

    public Task Remove(long storeId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _stored.Remove(storeId);
        }

        return Task.CompletedTask;
    }

    private Task Update(long storeId, Func<BotStoreRecord, BotStoreRecord> change)
    {
        lock (_gate)
        {
            if (_stored.TryGetValue(storeId, out var store))
            {
                _stored[storeId] = change(store);
            }
        }

        return Task.CompletedTask;
    }
}