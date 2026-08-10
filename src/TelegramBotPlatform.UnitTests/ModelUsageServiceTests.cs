using FluentResults;
using TelegramBotPlatform.Application.Models;
using TelegramBotPlatform.Persistence.Entities;
using TelegramBotPlatform.Persistence.Repositories;
using TelegramBotPlatform.Public.Bots;
using TelegramBotPlatform.Public.Models;

namespace TelegramBotPlatform.UnitTests;

/// <summary>
/// Metering, over the real <see cref="PostgresModelUsageStore"/> on the EF in-memory provider — the same
/// sanctioned exception <c>PostgresBotRegistryTests</c> takes, and for the same reason: the behaviour worth
/// pinning here (the lazy month rollover, the removal stamp, the purge) is the store's, and a fake store
/// asserting on itself would prove nothing about it.
/// </summary>
public sealed class ModelUsageServiceTests
{
    private const long BotId = 7;

    [Fact]
    public async Task RecordAttempt_CountsTheAttempt_AndTheTokensTheProviderReported()
    {
        await using var context = InMemoryDbContextFactory.Create();
        var service = new ModelUsageService(new PostgresModelUsageStore(context), Registry("Plant helper"));

        await service.RecordAttempt(BotId, new ModelUsage(180, 44), TestContext.Current.CancellationToken);

        var usage = await service.Get(BotId, TestContext.Current.CancellationToken);
        Assert.Equal((1L, 180L, 44L), (usage!.RequestCount, usage.InputTokens, usage.OutputTokens));
        Assert.Equal("Plant helper", usage.BotLabel);
    }

    [Fact]
    public async Task RecordAttempt_RecordsZeroTokens_WhenTheProviderReportedNone()
    {
        await using var context = InMemoryDbContextFactory.Create();
        var service = new ModelUsageService(new PostgresModelUsageStore(context), Registry());

        await service.RecordAttempt(BotId, usage: null, TestContext.Current.CancellationToken);

        // Counted as an attempt — it cost the platform a call — with zero tokens rather than an estimate.
        // Estimating would put a number the provider never said into the one figure a bill is reconciled
        // against.
        var usage = await service.Get(BotId, TestContext.Current.CancellationToken);
        Assert.Equal((1L, 0L, 0L), (usage!.RequestCount, usage.InputTokens, usage.OutputTokens));
    }

    [Fact]
    public async Task RecordAttempt_AccumulatesAcrossAttempts_WithinTheMonth()
    {
        await using var context = InMemoryDbContextFactory.Create();
        var service = new ModelUsageService(new PostgresModelUsageStore(context), Registry());
        await service.RecordAttempt(BotId, new ModelUsage(10, 5), TestContext.Current.CancellationToken);

        await service.RecordAttempt(BotId, new ModelUsage(3, 2), TestContext.Current.CancellationToken);

        var usage = await service.Get(BotId, TestContext.Current.CancellationToken);
        Assert.Equal((2L, 13L, 7L), (usage!.RequestCount, usage.InputTokens, usage.OutputTokens));
    }

    [Fact]
    public async Task RecordAttempt_ResetsACompletedMonthsFigures_BeforeApplyingItsIncrement()
    {
        await using var context = InMemoryDbContextFactory.Create();
        await SeedLastMonth(context, requestCount: 900, inputTokens: 500_000);
        var service = new ModelUsageService(new PostgresModelUsageStore(context), Registry());

        await service.RecordAttempt(BotId, new ModelUsage(4, 1), TestContext.Current.CancellationToken);

        // The rollover is lazy and happens on the write, so a live bot never carries a completed month's
        // figures into this one — no scheduler needs to have run for the number to be right.
        var usage = await service.Get(BotId, TestContext.Current.CancellationToken);
        Assert.Equal((1L, 4L, 1L), (usage!.RequestCount, usage.InputTokens, usage.OutputTokens));
        Assert.Equal(CurrentPeriodStart, usage.PeriodStart);
    }

    [Fact]
    public async Task Get_ReportsNoUsage_ForARowStampedWithACompletedMonth()
    {
        await using var context = InMemoryDbContextFactory.Create();
        await SeedLastMonth(context, requestCount: 900, inputTokens: 500_000);
        var service = new ModelUsageService(new PostgresModelUsageStore(context), Registry());

        var usage = await service.Get(BotId, TestContext.Current.CancellationToken);

        // Reads address the current month only. Returning last month's figures as this month's while the
        // sweep had not reached them yet would be worse than reporting nothing.
        Assert.Null(usage);
    }

    [Fact]
    public async Task MarkBotRemoved_FreezesTheRow_WithoutDeletingIt()
    {
        await using var context = InMemoryDbContextFactory.Create();
        var store = new PostgresModelUsageStore(context);
        var service = new ModelUsageService(store, Registry("Retired bot"));
        await service.RecordAttempt(BotId, new ModelUsage(9, 2), TestContext.Current.CancellationToken);

        await store.MarkBotRemoved(BotId, TestContext.Current.CancellationToken);

        // The month still has to reconcile for a bot retired half-way through it, so this is the one record
        // that outlives its subject — attributable, and marked as belonging to a bot that is gone.
        var usage = await service.Get(BotId, TestContext.Current.CancellationToken);
        Assert.True(usage!.BotRemoved);
        Assert.Equal((1L, 9L, 2L), (usage.RequestCount, usage.InputTokens, usage.OutputTokens));
        Assert.Equal("Retired bot", usage.BotLabel);
    }

    [Fact]
    public async Task PurgeCompletedMonths_RemovesOnlyTheRowsNothingWillWriteToAgain()
    {
        await using var context = InMemoryDbContextFactory.Create();
        await SeedLastMonth(context, requestCount: 900, inputTokens: 500_000);
        var store = new PostgresModelUsageStore(context);
        var service = new ModelUsageService(store, Registry());
        await service.RecordAttempt(botId: 99, new ModelUsage(1, 1), TestContext.Current.CancellationToken);

        var purged = await store.PurgeCompletedMonths(TestContext.Current.CancellationToken);

        Assert.Equal(1, purged);
        Assert.Equal([99L], (await service.List(TestContext.Current.CancellationToken)).Select(usage => usage.BotId));
    }

    private static DateTime CurrentPeriodStart =>
        new(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

    private static async Task SeedLastMonth(
        Persistence.PlatformDbContext context, long requestCount, long inputTokens)
    {
        context.BotModelUsage.Add(new BotModelUsageEntity
        {
            BotId = BotId,
            BotLabel = "Last month",
            PeriodStart = CurrentPeriodStart.AddMonths(-1),
            RequestCount = requestCount,
            InputTokens = inputTokens,
            OutputTokens = 0,
            UpdatedAt = DateTime.UtcNow.AddMonths(-1)
        });

        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RecordAttempt_CountsEveryAttempt_WhenSeveralLandForOneBotAtOnce()
    {
        // A bot handling several updates at once meters each attempt from its own scope, so these writes all
        // land on one row. What this guards is that many simultaneous writers neither collide on the primary
        // key nor throw: it does NOT demonstrate the lost update, because the in-memory provider completes
        // its async calls synchronously and the tasks rarely interleave. The deterministic proof of the
        // increment surviving a stale read is Record_ReReadsAndReApplies_WhenTheRowMovedAfterItWasRead.
        const int attempts = 16;
        var database = Guid.NewGuid().ToString();

        await Task.WhenAll(Enumerable.Range(0, attempts).Select(async _ =>
        {
            await using var context = InMemoryDbContextFactory.Create(database);
            await new ModelUsageService(new PostgresModelUsageStore(context), Registry("Plant helper"))
                .RecordAttempt(BotId, new ModelUsage(10, 5), TestContext.Current.CancellationToken);
        }));

        await using var reader = InMemoryDbContextFactory.Create(database);
        var usage = await new PostgresModelUsageStore(reader).Get(BotId, TestContext.Current.CancellationToken);
        Assert.Equal((16L, 160L, 80L), (usage!.RequestCount, usage.InputTokens, usage.OutputTokens));
    }

    [Fact]
    public async Task Record_ReReadsAndReApplies_WhenTheRowMovedAfterItWasRead()
    {
        // The lost update, made deterministic. `stale` reads the row into its tracker, another context then
        // records an attempt, and `stale` records one too — its FindAsync returns the tracked, now-outdated
        // entity without going back to the store. Untokened, its save would overwrite the other attempt and
        // the month would show 2 where 3 calls were made. The count is the whole point: it is reconciled
        // against a provider invoice (SC-025), so an increment that goes missing is a wrong bill.
        var database = Guid.NewGuid().ToString();
        await using var seed = InMemoryDbContextFactory.Create(database);
        await new PostgresModelUsageStore(seed).Record(BotId, "Plant helper", 10, 5, TestContext.Current.CancellationToken);

        await using var stale = InMemoryDbContextFactory.Create(database);
        await stale.BotModelUsage.FindAsync([BotId], TestContext.Current.CancellationToken);
        await using var other = InMemoryDbContextFactory.Create(database);
        await new PostgresModelUsageStore(other).Record(BotId, "Plant helper", 10, 5, TestContext.Current.CancellationToken);

        await new PostgresModelUsageStore(stale).Record(BotId, "Plant helper", 10, 5, TestContext.Current.CancellationToken);

        await using var reader = InMemoryDbContextFactory.Create(database);
        var usage = await new PostgresModelUsageStore(reader).Get(BotId, TestContext.Current.CancellationToken);
        Assert.Equal((3L, 30L, 15L), (usage!.RequestCount, usage.InputTokens, usage.OutputTokens));
    }

    private static StubBotRegistry Registry(string label = "Bot") => new(label);

    /// <summary>Present only for the label snapshot the store takes on every write.</summary>
    private sealed class StubBotRegistry(string label) : IBotRegistry
    {
        public Task<BotRegistration?> Get(long botId, CancellationToken cancellationToken = default) =>
            Task.FromResult<BotRegistration?>(new BotRegistration(
                botId, botId, null, label, "echo", BotStatus.Active, DateTime.UtcNow, DateTime.UtcNow));

        public Task<Result<BotRegistration>> Add(
            long telegramBotId, string? username, string label, string behaviorKey, byte[] encryptedToken,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<byte[]?> GetEncryptedToken(long botId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<BotRegistration>> List(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> UpdateStatus(long botId, BotStatus status, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> UpdateToken(
            long botId, long telegramBotId, byte[] encryptedToken, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> Remove(long botId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}