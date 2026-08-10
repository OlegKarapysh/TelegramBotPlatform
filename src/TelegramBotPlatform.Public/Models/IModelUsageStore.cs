namespace TelegramBotPlatform.Public.Models;

/// <summary>
/// Per-bot model consumption for the current UTC calendar month. Counts, token totals and an
/// operator-authored label — no message content and no model answer, here or anywhere else durable.
/// <para>
/// Reads address the <b>current month only</b>. A row stamped with an earlier period is treated as absent
/// rather than returned stale, so a completed month is never reported as this one's however long the sweep
/// takes to get to it.
/// </para>
/// </summary>
public interface IModelUsageStore
{
    /// <summary>This month's record for one bot, or null when it has none.</summary>
    Task<BotModelUsage?> Get(long botId, CancellationToken cancellationToken = default);

    /// <summary>Every bot with usage this month, <b>including removed ones</b>, ordered by bot id.</summary>
    Task<IReadOnlyList<BotModelUsage>> List(CancellationToken cancellationToken = default);

    /// <summary>
    /// Records <b>one provider attempt</b> — retries and failures included, which is what makes the request
    /// count a measure of what the platform attempted rather than of what the provider billed.
    /// <para>
    /// Rollover is lazy and happens here: a write landing on a row stamped with an earlier month resets the
    /// counters and restamps the period before applying its increment. A live bot therefore never carries a
    /// completed month's figures, with no scheduler needed for it to be correct.
    /// </para>
    /// </summary>
    Task Record(
        long botId,
        string botLabel,
        long inputTokens,
        long outputTokens,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stamps the bot's row as belonging to a removed bot, freezing it. Deliberately not a delete: this is
    /// the one record in the platform that outlives its subject, so the month still reconciles for a bot
    /// that was retired part-way through it.
    /// </summary>
    Task MarkBotRemoved(long botId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes every row stamped with a month that has completed, and answers how many.
    /// <para>
    /// This is what makes "no completed month is retained" literally true for the rows nothing writes to
    /// again: a live bot's row is reset by its next attempt, but a removed bot's would linger forever
    /// otherwise.
    /// </para>
    /// </summary>
    Task<int> PurgeCompletedMonths(CancellationToken cancellationToken = default);
}

/// <summary>
/// One bot's consumption this month. <paramref name="BotLabel"/> is a snapshot rather than a lookup, so a
/// removed bot's record stays attributable to something an operator recognises.
/// </summary>
public sealed record BotModelUsage(
    long BotId,
    string BotLabel,
    DateTime PeriodStart,
    long RequestCount,
    long InputTokens,
    long OutputTokens,
    bool BotRemoved,
    DateTime UpdatedAt);