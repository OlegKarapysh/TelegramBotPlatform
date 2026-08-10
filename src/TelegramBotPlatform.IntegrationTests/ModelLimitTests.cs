using Microsoft.EntityFrameworkCore;
using TelegramBotPlatform.Persistence;

namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// The spend controls, on the composed host: the two rate ceilings, what they cost the bot that meets one and
/// what they cost every other bot, and the month's figures an operator reconciles against an invoice.
/// <para>
/// Every refusal here is asserted against the <b>recording provider</b>, because the property that matters is
/// not "the bot was told no" but "the platform did not call the provider" — a limit that refused after the
/// call would have already spent the money it exists to save.
/// </para>
/// </summary>
public sealed class ModelLimitTests
{
    private const string BotToken = "111:limit-bot-token";
    private const string OtherBotToken = "222:other-limit-bot-token";
    private const string ThirdBotToken = "333:third-limit-bot-token";
    private const string PlatformCredential = "sk-platform-default";

    [Fact]
    public async Task ABotAtItsOwnLimit_MakesNoProviderCall_ForTheExcess()
    {
        await using var platform = PlatformTestHost.Start();
        var behavior = platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var bot = await ModelBot(platform, "Limited", BotToken, requestsPerMinute: 2);

        await DeliverAll(bot, 5, TestContext.Current.CancellationToken);

        // Two calls made, three refused before the port was touched — and each refusal names the bot's own
        // limit, so the operator raises the number that was actually binding.
        Assert.Equal(2, platform.Models.CallsFor(bot.Id).Count);
        var refusals = behavior.Failures.OfType<RateLimitedError>().ToArray();
        Assert.Equal(3, refusals.Length);
        Assert.All(refusals, refusal => Assert.Equal(RateLimitCeiling.Bot, refusal.Ceiling));
    }

    [Fact]
    public async Task ABotAtItsOwnLimit_LeavesEveryOtherBotAnswering()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var limited = await ModelBot(platform, "Limited", BotToken, requestsPerMinute: 1);
        var unlimited = await ModelBot(platform, "Unlimited", OtherBotToken, requestsPerMinute: 100);
        platform.Models.AnswerFor(unlimited.Id, "an answer");

        await Interleave(limited, unlimited, 4, TestContext.Current.CancellationToken);

        // Not "the other bot eventually recovered" but "the other bot never noticed": its requests reached
        // the provider and came back answered throughout the limited bot's refusals. No shared lock, queue or
        // budget may make one bot's ceiling another bot's problem.
        Assert.Equal(4, platform.Models.CallsFor(unlimited.Id).Count);
        Assert.Equal(["an answer", "an answer", "an answer", "an answer"], unlimited.Client.SentMessages);
        Assert.Single(platform.Models.CallsFor(limited.Id));
    }

    [Fact]
    public async Task ThePlatformCeiling_RefusesEvenABotOnItsOwnCredential()
    {
        await using var platform = PlatformTestHost.Start(new PlatformTestSettings { PlatformRequestsPerMinute = 2 });
        var behavior = platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var onDefault = await ModelBot(platform, "On the default", BotToken, requestsPerMinute: 100);
        var withOwn = await ModelBot(platform, "With its own", OtherBotToken, requestsPerMinute: 100);
        await platform.SetBotCredential(withOwn.Id, "sk-this-bots-own");
        await DeliverAll(onDefault, 2, TestContext.Current.CancellationToken);

        await DeliverAll(withOwn, 4, TestContext.Current.CancellationToken);

        // The ceiling covers every request regardless of which credential it draws on: a bot paying with its
        // own key is under it too, and its excess costs zero provider calls.
        Assert.Empty(platform.Models.CallsFor(withOwn.Id));
        var refusals = behavior.Failures.OfType<RateLimitedError>().ToArray();
        Assert.Equal(4, refusals.Length);
        Assert.All(refusals, refusal => Assert.Equal(RateLimitCeiling.Platform, refusal.Ceiling));
    }

    [Fact]
    public async Task APlatformCeilingSaturation_MarksNoBotFailing()
    {
        await using var platform = PlatformTestHost.Start(new PlatformTestSettings { PlatformRequestsPerMinute = 1 });
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var first = await ModelBot(platform, "First", BotToken, requestsPerMinute: 100);
        var second = await ModelBot(platform, "Second", OtherBotToken, requestsPerMinute: 100);
        await DeliverAll(first, 1, TestContext.Current.CancellationToken);

        await Interleave(first, second, 4, TestContext.Current.CancellationToken);

        // The whole fleet is being refused, and none of it is unwell. Counting these would turn a deliberate
        // cost control into a fleet-wide outage signal — the one failure mode this classification exists for.
        Assert.Equal(nameof(BotStatus.Active), (await first.Current()).Status);
        Assert.Equal(nameof(BotStatus.Active), (await second.Current()).Status);
    }

    [Fact]
    public async Task OneUserMessageCostingFourAttempts_CountsFourAgainstTheLimitAndTheMonth()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var bot = await ModelBot(platform, "Retrying", BotToken, requestsPerMinute: 10, maxRetries: 3);
        platform.Models.Fail(new TemporarilyUnavailableError("provider down"), times: 3);
        platform.Models.Answer("the answer on the fourth attempt");

        var replies = await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);

        // Rate and usage are both counted per provider ATTEMPT, not per user message. A retry that was not
        // charged would let a failing bot quietly spend several times its configured allowance.
        Assert.Equal(["the answer on the fourth attempt"], replies);
        Assert.Equal(4, platform.Models.CallsFor(bot.Id).Count);
        Assert.Equal(4, (await platform.Admin.GetBotUsageOk(bot.Id)).RequestCount);
    }

    [Fact]
    public async Task ALimitReachedMidRetry_StopsTheOperation_WithRetriesUnspent()
    {
        await using var platform = PlatformTestHost.Start();
        var behavior = platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var bot = await ModelBot(platform, "Retrying", BotToken, requestsPerMinute: 2, maxRetries: 3);
        platform.Models.Fail(new TemporarilyUnavailableError("provider down"), times: 10);

        await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);

        // Two attempts spend the allowance; the third is refused before the call, and that ends the operation
        // with two retries still unspent rather than escalating against a limit that is already binding.
        Assert.Equal(2, platform.Models.CallsFor(bot.Id).Count);
        Assert.IsType<RateLimitedError>(behavior.Failures[^1]);
    }

    [Fact]
    public async Task EveryAttempt_IsAttributedToExactlyOneBot_IncludingOneRemovedThisMonth()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var kept = await ModelBot(platform, "Kept", BotToken, requestsPerMinute: 100);
        var alsoKept = await ModelBot(platform, "Also kept", OtherBotToken, requestsPerMinute: 100);
        var retired = await ModelBot(platform, "Retired", ThirdBotToken, requestsPerMinute: 100);
        await DeliverAll(kept, 3, TestContext.Current.CancellationToken);
        await DeliverAll(alsoKept, 2, TestContext.Current.CancellationToken);
        await DeliverAll(retired, 4, TestContext.Current.CancellationToken);
        await platform.Admin.RemoveBotOk(retired.Id);

        var records = await platform.Admin.ListUsageOk();

        // The summed per-bot figures are the platform total, which is only true if every attempt landed in
        // exactly one record — none unattributed, none double-counted, and the retired bot's still there.
        Assert.Equal(platform.Models.Calls.Count, records.Sum(record => record.RequestCount));
        Assert.Equal([(kept.Id, 3L), (alsoKept.Id, 2L), (retired.Id, 4L)],
            records.Select(record => (record.BotId, record.RequestCount)));
        var retiredRecord = records.Single(record => record.BotId == retired.Id);
        Assert.True(retiredRecord.Removed);
        Assert.Equal("Retired", retiredRecord.Label);
    }

    [Fact]
    public async Task RemovingABot_TakesItsConfigurationAndCredential_ButLeavesTheMonthsUsage()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var bot = await ModelBot(platform, "Retired", BotToken, requestsPerMinute: 100);
        await platform.SetBotCredential(bot.Id, "sk-this-bots-own");
        await DeliverAll(bot, 2, TestContext.Current.CancellationToken);

        await platform.Admin.RemoveBotOk(bot.Id);

        // Asserted against the database rather than through the API, because the point is what SURVIVES: an
        // endpoint answering 404 proves nothing about whether an encrypted credential is still on disk.
        await platform.InScope(async services =>
        {
            var context = services.GetRequiredService<PlatformDbContext>();
            var cancellationToken = TestContext.Current.CancellationToken;

            Assert.Empty(await context.BotModelConfigurations
                .Where(configuration => configuration.BotId == bot.Id)
                .ToListAsync(cancellationToken));
            Assert.Empty(await context.ModelCredentials
                .Where(credential => credential.BotId == bot.Id)
                .ToListAsync(cancellationToken));

            var usage = await context.BotModelUsage.SingleAsync(row => row.BotId == bot.Id, cancellationToken);
            Assert.True(usage.BotRemoved);
            Assert.Equal(2, usage.RequestCount);
        });
    }

    /// <summary>A bot on the model-calling behavior with the limits this file is about, and nothing else varied.</summary>
    private static async Task<HostedBot> ModelBot(
        PlatformTestHost platform, string label, string token, int requestsPerMinute, int maxRetries = 0)
    {
        var bot = await platform.RegisterBot(label, ModelCallingBehavior.DefaultKey, token);
        await platform.ConfigureModel(
            bot.Id,
            new BotModelSettings("gpt-4o-mini", RequestsPerMinute: requestsPerMinute, MaxRetries: maxRetries));

        return bot;
    }

    /// <summary>
    /// Delivers <paramref name="count"/> updates and waits until the bot has replied to all of them — the
    /// behavior answers on refusal too, so a reply is the signal that an update has been fully handled.
    /// </summary>
    private static async Task DeliverAll(HostedBot bot, int count, CancellationToken cancellationToken)
    {
        var expected = bot.Client.SentMessages.Count + count;

        for (var delivered = 0; delivered < count; delivered++)
        {
            await bot.DeliverOk($"update {delivered}");
        }

        await bot.Client.WaitForSentMessages(expected, cancellationToken);
    }

    /// <summary>
    /// Alternates updates between two bots, so the second one's traffic runs <em>during</em> the first one's
    /// refusals rather than after them — which is the difference between "unaffected" and "recovered".
    /// </summary>
    private static async Task Interleave(
        HostedBot first, HostedBot second, int each, CancellationToken cancellationToken)
    {
        var expectedFirst = first.Client.SentMessages.Count + each;
        var expectedSecond = second.Client.SentMessages.Count + each;

        for (var delivered = 0; delivered < each; delivered++)
        {
            await first.DeliverOk($"update {delivered}");
            await second.DeliverOk($"update {delivered}");
        }

        await first.Client.WaitForSentMessages(expectedFirst, cancellationToken);
        await second.Client.WaitForSentMessages(expectedSecond, cancellationToken);
    }
}