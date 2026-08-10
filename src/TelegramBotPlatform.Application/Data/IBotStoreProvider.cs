namespace TelegramBotPlatform.Application.Data;

/// <summary>
/// The engine behind bot stores: it opens connections, creates and drops stores, runs scripts and statements,
/// and measures a store's size. It holds <b>no policy</b> — no budget, no classification decision, no health
/// judgement. Those all live in <see cref="BotDataService"/> and <see cref="StorageMigrator"/>, so swapping
/// the engine cannot change how the platform behaves.
/// <para>
/// This port is deliberately <b>not</b> in <c>Public</c>, exactly as <c>IModelProvider</c> is not: a plugin
/// references only the SDK assembly, so it cannot name this type and therefore cannot reach a connection or
/// a store that is not its own. That is what makes the isolation structural rather than a matter of care.
/// </para>
/// </summary>
public interface IBotStoreProvider
{
    /// <summary>
    /// Mints the names a new store will live under. Random rather than derived from the bot id or the
    /// catalog row: a name is not a secret, but one that encodes a bot id invites a behavior to guess its
    /// neighbour's, and there is nothing to gain by letting it. Minting also breaks the ordering problem —
    /// the schema has to be named before the row that records it exists.
    /// </summary>
    StoreNames NewStore();

    /// <summary>
    /// Opens the single transaction in which every store change happens, holding the cross-instance lock for
    /// its duration. One session covers a whole fleet upgrade, which is what makes "every store reaches the
    /// new version, or none does" the database's guarantee rather than a compensation routine.
    /// </summary>
    Task<IStoreUpgradeSession> BeginUpgrade(CancellationToken cancellationToken);

    /// <summary>Opens a behavior-facing session against one store, already constrained to it.</summary>
    Task<IBotStoreSession> OpenSession(string schemaName, string roleName, CancellationToken cancellationToken);

    /// <summary>The store's current size in bytes. A catalog aggregation, not a lookup — swept, not per write.</summary>
    Task<long> MeasureFootprint(string schemaName, CancellationToken cancellationToken);
}

/// <summary>
/// One transaction spanning every store the caller touches, plus the lock that stops a second instance
/// working on the same stores at the same time. Disposing without <see cref="Commit"/> rolls everything back,
/// which is the path every refusal takes.
/// </summary>
public interface IStoreUpgradeSession : IAsyncDisposable
{
    Task CreateStore(string schemaName, string roleName, CancellationToken cancellationToken);

    Task DropStore(string schemaName, string roleName, CancellationToken cancellationToken);

    /// <summary>What this store has already run, newest version last. Empty for a store just created.</summary>
    Task<IReadOnlyList<AppliedScript>> ReadHistory(string schemaName, CancellationToken cancellationToken);

    /// <summary>
    /// Runs one script against one store and records it, in this same transaction — the history row and the
    /// change it describes commit together or not at all.
    /// </summary>
    Task ApplyScript(string schemaName, StorageScript script, string checksum, CancellationToken cancellationToken);

    Task Commit(CancellationToken cancellationToken);
}

/// <summary>
/// A behavior-facing session against exactly one store. Disposal releases the connection, rolls back any open
/// transaction, and returns the connection's identity to the platform's own — whatever happened above it.
/// </summary>
public interface IBotStoreSession : IAsyncDisposable
{
    Task<DataRows> Query(
        string statement,
        IReadOnlyDictionary<string, object?> values,
        TimeSpan timeout,
        int maxRows,
        CancellationToken cancellationToken);

    Task<int> Execute(
        string statement,
        IReadOnlyDictionary<string, object?> values,
        TimeSpan timeout,
        CancellationToken cancellationToken);

    /// <summary>Begins an all-or-nothing unit at the isolation level that turns a lost update into a conflict.</summary>
    Task BeginTransaction(CancellationToken cancellationToken);

    Task CommitTransaction(CancellationToken cancellationToken);

    Task RollbackTransaction(CancellationToken cancellationToken);
}

/// <summary>One row of a store's applied history, read back from inside the store itself.</summary>
public sealed record AppliedScript(int Version, string Name, string Checksum);

/// <summary>Where a store lives and the identity that may reach it. Both fit Postgres' 63-byte identifier limit.</summary>
public sealed record StoreNames(string SchemaName, string RoleName);

/// <summary>
/// What went wrong, in terms the Application layer can act on without knowing an engine's error codes.
/// <para>
/// The split is deliberate: only the adapter knows that <c>40001</c> means a serialization failure or that
/// <c>42501</c> means insufficient privilege, so translating those is adapter work. Deciding what each kind
/// means for the bot's health, and which <see cref="DataError"/> the behavior sees, is policy and stays in
/// <see cref="BotDataService"/>.
/// </para>
/// </summary>
public enum StoreFailureKind
{
    /// <summary>The statement was rejected or failed on its own terms.</summary>
    StatementFailed,

    /// <summary>The statement's deadline elapsed.</summary>
    TimedOut,

    /// <summary>The database could not be reached.</summary>
    Unavailable,

    /// <summary>A concurrent writer won; retrying is meaningful.</summary>
    Conflict,

    /// <summary>The statement reached for something this connection is not permitted to touch.</summary>
    OutOfBounds,

    /// <summary>
    /// The result passed the row ceiling the platform handed down, and reading stopped there.
    /// <para>
    /// A separate kind rather than a plain statement failure, because the two mean opposite things for the
    /// bot's health: this one is the platform refusing on the bot's behalf, which is not evidence the bot
    /// cannot serve. The adapter reports only the <em>fact</em> — that the ceiling it was given was reached —
    /// and it has to be the adapter, because only it holds the reader that can stop before materialising the
    /// rest.
    /// </para>
    /// </summary>
    ResultTooLarge
}

/// <summary>
/// Thrown by a provider so the Application layer can classify a failure without referencing an engine's
/// exception types. Providers throw it; <see cref="BotDataService"/> is the only thing that catches it.
/// </summary>
public sealed class StoreFailureException(StoreFailureKind kind, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public StoreFailureKind Kind { get; } = kind;
}