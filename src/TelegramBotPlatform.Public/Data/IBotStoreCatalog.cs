namespace TelegramBotPlatform.Public.Data;

/// <summary>
/// What the platform knows about a bot store without opening it: where it lives, what version it is on, and
/// how big it was when last measured.
/// <para>
/// The authoritative version lives <em>inside</em> the store, committed with the DDL that advanced it.
/// <see cref="Version"/> here is a denormalised copy, written in the same transaction, so that listing every
/// store and locating one bot's are both catalog reads rather than a scan of a thousand stores.
/// </para>
/// </summary>
/// <param name="Id">Surrogate. Also the source of <paramref name="SchemaName"/>, so neither is guessable from a bot id.</param>
/// <param name="TelegramBotId">Half the natural key — Telegram's identity, stable across remove and re-register.</param>
/// <param name="BehaviorKey">The other half. A store belongs to exactly one bot and one behavior.</param>
/// <param name="BotId">
/// The registry row that currently owns this store, or <see langword="null"/> when it is <b>orphaned</b>: the
/// bot was removed and its data deliberately outlived the registration.
/// </param>
/// <param name="SchemaName">Where the store's tables live.</param>
/// <param name="RoleName">The identity a behavior's connection assumes to reach it, and nothing else.</param>
/// <param name="Version">Highest script version applied, as of the last write to this row.</param>
/// <param name="Bytes">Size at the last measurement, or <see langword="null"/> before the first sweep.</param>
/// <param name="MeasuredAt">When <paramref name="Bytes"/> was taken.</param>
public sealed record BotStoreRecord(
    long Id,
    long TelegramBotId,
    string BehaviorKey,
    long? BotId,
    string SchemaName,
    string RoleName,
    int Version,
    long? Bytes,
    DateTime? MeasuredAt)
{
    /// <summary>No registered bot owns this store; its data outlived the registration.</summary>
    public bool Orphaned => BotId is null;
}

/// <summary>
/// The index of bot stores. Holds no data of any bot's — only where each store is and what state it is in —
/// which is why it sits in <c>Public</c> alongside <c>IBotRegistry</c> and <c>IModelConfigurationStore</c>
/// rather than behind the Application boundary the credential-bearing stores sit behind.
/// </summary>
public interface IBotStoreCatalog
{
    Task<IReadOnlyList<BotStoreRecord>> List(CancellationToken cancellationToken = default);

    /// <summary>The store the given registered bot is currently using, if it has one.</summary>
    Task<BotStoreRecord?> ForBot(long botId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The store for this Telegram bot and behavior, alive or orphaned. This is the lookup that makes
    /// re-registration reattach rather than start empty.
    /// </summary>
    Task<BotStoreRecord?> Find(long telegramBotId, string behaviorKey, CancellationToken cancellationToken = default);

    /// <summary>Records a newly created store and returns it with its allocated <c>Id</c>.</summary>
    Task<BotStoreRecord> Add(
        long telegramBotId,
        string behaviorKey,
        long botId,
        string schemaName,
        string roleName,
        CancellationToken cancellationToken = default);

    /// <summary>Points an existing store at the bot registration now using it — the reattach half of FR-017.</summary>
    Task Attach(long storeId, long botId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks the store orphaned when its bot is removed. Deliberately not a delete: the data outlives the
    /// registration so a mistaken removal is recoverable.
    /// </summary>
    Task Detach(long botId, CancellationToken cancellationToken = default);

    Task SetVersion(long storeId, int version, CancellationToken cancellationToken = default);

    Task SetFootprint(long storeId, long bytes, DateTime measuredAt, CancellationToken cancellationToken = default);

    /// <summary>Forgets a store the operator explicitly destroyed. The only path that removes a row.</summary>
    Task Remove(long storeId, CancellationToken cancellationToken = default);
}