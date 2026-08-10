namespace TelegramBotPlatform.Persistence.Entities;

/// <summary>
/// The index row for one bot store — where it lives, what version it is on, how big it was when last
/// measured. The data itself lives in <see cref="SchemaName"/>, which this platform never reads.
/// <para>
/// Keyed naturally by <see cref="TelegramBotId"/> and <see cref="BehaviorKey"/>, <b>not</b> by the registry's
/// <see cref="BotId"/>, and that is the load-bearing choice here. Removing a bot deletes its registry row, so
/// a re-registered bot is handed a new <c>Id</c> — keying on it would make "the same bot reattaches to its
/// existing store" impossible to honour. <see cref="TelegramBotId"/> is Telegram's own identity and survives
/// the round trip.
/// </para>
/// <para>
/// <see cref="BotId"/> is deliberately <b>not</b> a foreign key, and is nullable; see the mapping in
/// <c>PlatformDbContext</c> for why.
/// </para>
/// </summary>
public sealed class BotStoreEntity
{
    public long Id { get; set; }

    public long TelegramBotId { get; set; }

    public required string BehaviorKey { get; set; }

    /// <summary>The registration currently using this store, or null when it is orphaned.</summary>
    public long? BotId { get; set; }

    public required string SchemaName { get; set; }

    public required string RoleName { get; set; }

    /// <summary>
    /// Denormalised copy of the highest script version applied. The authoritative record is inside the store,
    /// committed with the DDL; this copy exists so listing a thousand stores is one query rather than a
    /// thousand connections.
    /// </summary>
    public int Version { get; set; }

    /// <summary>Size at the last sweep, or null before the first one.</summary>
    public long? Bytes { get; set; }

    public DateTime? MeasuredAt { get; set; }

    public DateTime CreatedAt { get; set; }
}