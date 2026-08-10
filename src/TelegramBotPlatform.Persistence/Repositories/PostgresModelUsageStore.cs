namespace TelegramBotPlatform.Persistence.Repositories;

/// <summary>
/// Per-bot model usage over Postgres, one row per bot covering the current UTC calendar month.
/// <para>
/// Two things here are the whole design rather than implementation detail: reads address the current month
/// only, so a row the sweep has not reached yet is never reported as this month's; and rollover happens on
/// write, so a live bot's counters are correct without any scheduler having run.
/// </para>
/// </summary>
public sealed class PostgresModelUsageStore(PlatformDbContext dbContext) : IModelUsageStore
{
    public async Task<BotModelUsage?> Get(long botId, CancellationToken cancellationToken = default)
    {
        var periodStart = CurrentPeriodStart();

        var entity = await dbContext.BotModelUsage
            .AsNoTracking()
            .SingleOrDefaultAsync(
                usage => usage.BotId == botId && usage.PeriodStart == periodStart, cancellationToken);

        return entity is null ? null : ToDto(entity);
    }

    public async Task<IReadOnlyList<BotModelUsage>> List(CancellationToken cancellationToken = default)
    {
        var periodStart = CurrentPeriodStart();

        var entities = await dbContext.BotModelUsage
            .AsNoTracking()
            .Where(usage => usage.PeriodStart == periodStart)
            .OrderBy(usage => usage.BotId)
            .ToListAsync(cancellationToken);

        return entities.Select(ToDto).ToArray();
    }

    // Unlike every other write in this schema, this one ACCUMULATES: it adds to what it read rather than
    // replacing it, so losing a race loses a provider attempt out of the month's total instead of merely
    // losing an edit. The Version concurrency token makes the losing save fail, and ConcurrentWrite re-reads
    // the row and re-applies the increment to what is actually there — which is also what makes two
    // first-attempts landing together insert once and increment once, rather than colliding on the key.
    public Task Record(
        long botId,
        string botLabel,
        long inputTokens,
        long outputTokens,
        CancellationToken cancellationToken = default) =>
        ConcurrentWrite.Run(
            async token =>
            {
                var now = DateTime.UtcNow;
                var periodStart = CurrentPeriodStart(now);
                var entity = await dbContext.BotModelUsage.FindAsync([botId], token);

                if (entity is null)
                {
                    entity = new BotModelUsageEntity { BotId = botId, BotLabel = botLabel, PeriodStart = periodStart };
                    dbContext.BotModelUsage.Add(entity);
                }
                else if (entity.PeriodStart < periodStart)
                {
                    // The lazy rollover: this attempt belongs to a month the row does not, so the completed
                    // month's figures are cleared before the increment lands rather than being added to.
                    entity.PeriodStart = periodStart;
                    entity.RequestCount = 0;
                    entity.InputTokens = 0;
                    entity.OutputTokens = 0;
                }

                entity.BotLabel = botLabel;
                entity.RequestCount += 1;
                entity.InputTokens += inputTokens;
                entity.OutputTokens += outputTokens;
                entity.UpdatedAt = now;
                entity.Version = Guid.NewGuid();

                await dbContext.SaveChangesAsync(token);
            },
            cancellationToken);

    public Task MarkBotRemoved(long botId, CancellationToken cancellationToken = default) =>
        ConcurrentWrite.Run(
            async token =>
            {
                var entity = await dbContext.BotModelUsage.FindAsync([botId], token);
                if (entity is null)
                {
                    // A bot that never reached a model leaves nothing to stamp, which is not a failure.
                    return;
                }

                entity.BotRemoved = true;
                entity.UpdatedAt = DateTime.UtcNow;
                entity.Version = Guid.NewGuid();
                await dbContext.SaveChangesAsync(token);
            },
            cancellationToken);

    public async Task<int> PurgeCompletedMonths(CancellationToken cancellationToken = default)
    {
        var periodStart = CurrentPeriodStart();

        // Loaded and removed rather than ExecuteDelete: this is one small row per bot, and the bulk operator
        // is unsupported by the in-memory provider the test suite runs the real store against.
        var stale = await dbContext.BotModelUsage
            .Where(usage => usage.PeriodStart < periodStart)
            .ToListAsync(cancellationToken);

        if (stale.Count == 0)
        {
            return 0;
        }

        dbContext.BotModelUsage.RemoveRange(stale);
        await dbContext.SaveChangesAsync(cancellationToken);

        return stale.Count;
    }

    /// <summary>First instant of the current UTC calendar month — the period every row is stamped with.</summary>
    private static DateTime CurrentPeriodStart(DateTime? utcNow = null)
    {
        var now = utcNow ?? DateTime.UtcNow;

        return new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
    }

    private static BotModelUsage ToDto(BotModelUsageEntity entity) => new(
        entity.BotId,
        entity.BotLabel,
        entity.PeriodStart,
        entity.RequestCount,
        entity.InputTokens,
        entity.OutputTokens,
        entity.BotRemoved,
        entity.UpdatedAt);
}