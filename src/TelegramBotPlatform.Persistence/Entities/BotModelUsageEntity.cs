namespace TelegramBotPlatform.Persistence.Entities;

/// <summary>
/// One bot's model consumption for the current UTC calendar month — the one record in this platform that
/// outlives its subject, and the only trace a removed bot leaves.
/// <para>
/// <see cref="BotId"/> is deliberately <b>not</b> a foreign key; see the mapping in
/// <c>PlatformDbContext</c> for why. Nothing here originates from a Telegram user or from a model:
/// <see cref="BotLabel"/> is operator-authored and is the only string.
/// </para>
/// </summary>
public sealed class BotModelUsageEntity
{
    public long BotId { get; set; }

    /// <summary>First instant of the UTC calendar month these counters cover.</summary>
    public DateTime PeriodStart { get; set; }

    /// <summary>Every provider call <em>attempt</em> — retries and failures included.</summary>
    public long RequestCount { get; set; }

    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }

    /// <summary>Snapshot of the bot's label, so a removed bot's row stays attributable to something recognisable.</summary>
    public required string BotLabel { get; set; }

    public bool BotRemoved { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// Concurrency token, changed on every write. This row is the only one the platform <em>accumulates</em>
    /// into rather than overwrites, and an increment is a read-modify-write: without a token, two attempts
    /// metered at once both read the same count and both store <c>n+1</c>, so one provider call goes
    /// unrecorded and the month quietly undercounts the bill it is reconciled against (FR-025, SC-025).
    /// With one, the second save is refused and <see cref="ConcurrentWrite"/> re-reads and re-applies.
    /// </summary>
    public Guid Version { get; set; }
}