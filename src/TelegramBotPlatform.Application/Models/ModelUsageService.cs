namespace TelegramBotPlatform.Application.Models;

/// <summary>
/// Per-bot consumption for the current UTC month: what the platform attempted, and what the provider said it
/// cost.
/// <para>
/// The two figures answer different questions and must not be confused for one another. <b>Request count is
/// an operational measure</b> — one per provider attempt, retries and failures included — so a high count
/// against near-zero tokens is the signature of a bot that keeps failing rather than one that is busy.
/// <b>Token figures are a billing measure</b>, exactly what the provider reported and never an estimate, so
/// they stay reconcilable against an invoice.
/// </para>
/// </summary>
public sealed class ModelUsageService(IModelUsageStore store, IBotRegistry botRegistry)
{
    /// <summary>
    /// Records one provider attempt. <paramref name="usage"/> is null for an attempt that failed before the
    /// provider reported anything, and <b>zero is recorded rather than estimated</b>: putting a number the
    /// provider never said into the one figure an operator reconciles against a bill would corrupt exactly
    /// the thing it is for.
    /// </summary>
    public async Task RecordAttempt(long botId, ModelUsage? usage, CancellationToken cancellationToken = default)
    {
        // Snapshotted per write rather than joined at read time, because the row outlives the bot: a bot
        // removed part-way through the month must still be attributable to a name its operator recognises.
        var label = (await botRegistry.Get(botId, cancellationToken))?.Label ?? $"Bot {botId}";

        await store.Record(botId, label, usage?.InputTokens ?? 0, usage?.OutputTokens ?? 0, cancellationToken);
    }

    /// <summary>This month's record for one bot, or null when it has none.</summary>
    public Task<BotModelUsage?> Get(long botId, CancellationToken cancellationToken = default) =>
        store.Get(botId, cancellationToken);

    /// <summary>
    /// Every bot with usage this month, <b>including removed ones</b> — which is what makes summing the
    /// per-bot figures give the true platform total rather than an approximation of it.
    /// </summary>
    public Task<IReadOnlyList<BotModelUsage>> List(CancellationToken cancellationToken = default) =>
        store.List(cancellationToken);
}