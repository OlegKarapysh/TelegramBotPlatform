using TelegramBotPlatform.Application.Data;
using TelegramBotPlatform.Public.Data;

namespace TelegramBotPlatform.UnitTests;

/// <summary>The store index, in a dictionary. Records what the registration path did to it.</summary>
public sealed class FakeBotStoreCatalog : IBotStoreCatalog
{
    private long _nextId = 1;

    public Dictionary<long, BotStoreRecord> Stored { get; } = [];

    /// <summary>Bots whose store was detached rather than destroyed — the assertion Remove is about.</summary>
    public List<long> Detached { get; } = [];

    public Task<IReadOnlyList<BotStoreRecord>> List(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<BotStoreRecord>>(Stored.Values.ToArray());

    public Task<BotStoreRecord?> ForBot(long botId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Stored.Values.SingleOrDefault(store => store.BotId == botId));

    public Task<BotStoreRecord?> Find(
        long telegramBotId, string behaviorKey, CancellationToken cancellationToken = default) =>
        Task.FromResult(
            Stored.Values.SingleOrDefault(
                store => store.TelegramBotId == telegramBotId && store.BehaviorKey == behaviorKey));

    public Task<BotStoreRecord> Add(
        long telegramBotId,
        string behaviorKey,
        long botId,
        string schemaName,
        string roleName,
        CancellationToken cancellationToken = default)
    {
        var record = new BotStoreRecord(
            _nextId++, telegramBotId, behaviorKey, botId, schemaName, roleName, 0, null, null);
        Stored[record.Id] = record;

        return Task.FromResult(record);
    }

    public Task Attach(long storeId, long botId, CancellationToken cancellationToken = default)
    {
        Stored[storeId] = Stored[storeId] with { BotId = botId };

        return Task.CompletedTask;
    }

    public Task Detach(long botId, CancellationToken cancellationToken = default)
    {
        Detached.Add(botId);

        foreach (var (id, store) in Stored.Where(entry => entry.Value.BotId == botId).ToArray())
        {
            Stored[id] = store with { BotId = null };
        }

        return Task.CompletedTask;
    }

    public Task SetVersion(long storeId, int version, CancellationToken cancellationToken = default)
    {
        Stored[storeId] = Stored[storeId] with { Version = version };

        return Task.CompletedTask;
    }

    public Task SetFootprint(
        long storeId, long bytes, DateTime measuredAt, CancellationToken cancellationToken = default)
    {
        Stored[storeId] = Stored[storeId] with { Bytes = bytes, MeasuredAt = measuredAt };

        return Task.CompletedTask;
    }

    public Task Remove(long storeId, CancellationToken cancellationToken = default)
    {
        Stored.Remove(storeId);

        return Task.CompletedTask;
    }
}

/// <summary>
/// A store engine that records what it was asked to do and does none of it. Enough for the registration
/// tests, whose behaviors ship no scripts — the paths that genuinely need an engine are integration tests,
/// where a real SQLite one runs.
/// </summary>
public sealed class FakeBotStoreProvider : IBotStoreProvider
{
    public List<string> Created { get; } = [];

    public List<string> Dropped { get; } = [];

    /// <summary>Every script this engine was asked to run, in order, as <c>schema@version</c>.</summary>
    public List<string> Applied { get; } = [];

    /// <summary>
    /// How many transactions were opened. The assertion that a fleet upgrade is <b>one</b> batch rather than a
    /// per-store loop, which is what makes FR-019 the database's guarantee.
    /// </summary>
    public int SessionsOpened { get; private set; }

    public int Commits { get; private set; }

    /// <summary>What a store has already run, keyed by schema. Empty for a store this fake just created.</summary>
    public Dictionary<string, List<AppliedScript>> History { get; } = new(StringComparer.Ordinal);

    /// <summary>When set, applying a script at this version throws — the failing upgrade a rollback needs.</summary>
    public int? FailAtVersion { get; set; }

    public StoreNames NewStore()
    {
        var suffix = Guid.NewGuid().ToString("n");

        return new StoreNames($"store_{suffix}", $"store_{suffix}_r");
    }

    public Task<IStoreUpgradeSession> BeginUpgrade(CancellationToken cancellationToken)
    {
        SessionsOpened++;

        return Task.FromResult<IStoreUpgradeSession>(new Session(this));
    }

    public Task<IBotStoreSession> OpenSession(
        string schemaName, string roleName, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Statements belong to the integration tests, where a real engine runs.");

    public Task<long> MeasureFootprint(string schemaName, CancellationToken cancellationToken) => Task.FromResult(0L);

    private sealed class Session(FakeBotStoreProvider owner) : IStoreUpgradeSession
    {
        public Task CreateStore(string schemaName, string roleName, CancellationToken cancellationToken)
        {
            owner.Created.Add(schemaName);

            return Task.CompletedTask;
        }

        public Task DropStore(string schemaName, string roleName, CancellationToken cancellationToken)
        {
            owner.Dropped.Add(schemaName);

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AppliedScript>> ReadHistory(string schemaName, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AppliedScript>>(
                owner.History.TryGetValue(schemaName, out var history) ? history : []);

        public Task ApplyScript(
            string schemaName, StorageScript script, string checksum, CancellationToken cancellationToken)
        {
            if (owner.FailAtVersion == script.Version)
            {
                throw new StoreFailureException(
                    StoreFailureKind.StatementFailed, $"Injected: version {script.Version} failed.");
            }

            owner.Applied.Add($"{schemaName}@{script.Version}");

            if (!owner.History.TryGetValue(schemaName, out var history))
            {
                owner.History[schemaName] = history = [];
            }

            history.Add(new AppliedScript(script.Version, script.Name, checksum));

            return Task.CompletedTask;
        }

        public Task Commit(CancellationToken cancellationToken)
        {
            owner.Commits++;

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}