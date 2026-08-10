using Telegram.Bot.Requests;
using TelegramBotPlatform.Application;

namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// What a model failure does to the bot that met it, to the bots that did not, and to what an operator sees.
/// <para>
/// The composition is the point. A model failure arrives at the behavior as a <c>Result</c>, so a
/// well-written behavior handles it and <b>returns normally</b> — which means the router cannot tell a
/// healthy update from a total outage by whether the behavior threw. Every health assertion below would pass
/// against a router that simply recorded success on every update, were it not for the signal the completion
/// service leaves in the update's own scope. That interaction is only observable here, with all of it
/// composed.
/// </para>
/// </summary>
public sealed class ModelFailureTests
{
    private const string BotToken = "111:failure-bot-token";
    private const string OtherBotToken = "222:other-failure-bot-token";
    private const string PlatformCredential = "sk-platform-default";

    [Theory]
    [MemberData(nameof(ProviderFailures))]
    public async Task AProviderFailure_ReachesTheBehaviorAsItsOwnCategory(ModelError failure)
    {
        await using var platform = PlatformTestHost.Start();
        var behavior = platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var bot = await ModelBot(platform, "Failing bot", BotToken);
        platform.Models.Fail(failure);

        var replies = await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);

        // The category survives the whole path — provider port, orchestrator, seam, plugin boundary — as a
        // type rather than as a phrase, which is what lets a behavior act on it at all.
        Assert.Same(failure, Assert.Single(behavior.Failures));
        Assert.Single(replies);
    }

    [Fact]
    public async Task ABotWhoseModelKeepsFailing_KeepsRunning_AtNormalCadence()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var bot = await ModelBot(platform, "Failing bot", BotToken);
        platform.Models.Fail(new TemporarilyUnavailableError("provider down"), times: 20);
        await DeliverAll(bot, BotHealthTracker.FailureThreshold, TestContext.Current.CancellationToken);
        await WaitForStatus(bot, BotStatus.Failing);

        var response = await bot.Deliver("still listening");

        // Flagged, never throttled and never taken down: an outage at the provider is not a reason to stop
        // serving a bot the operator has not touched.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(bot.Id, platform.Clients.LiveBotIds);
        Assert.Empty(bot.Client.RequestsOf<DeleteWebhookRequest>());
    }

    [Fact]
    public async Task AModelOutageOnOneBot_LeavesEveryOtherBotAnswering()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var failing = await ModelBot(platform, "Failing", BotToken);
        var healthy = await ModelBot(platform, "Healthy", OtherBotToken);
        platform.Models.AnswerFor(healthy.Id, "the healthy bot's answer");
        platform.Models.Fail(new TemporarilyUnavailableError("provider down"), times: BotHealthTracker.FailureThreshold);
        await DeliverAll(failing, BotHealthTracker.FailureThreshold, TestContext.Current.CancellationToken);
        await WaitForStatus(failing, BotStatus.Failing);

        var replies = await healthy.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);

        Assert.Equal(["the healthy bot's answer"], replies);
        Assert.Equal(nameof(BotStatus.Active), (await healthy.Current()).Status);
    }

    // The health decision, which is the half of this feature that would have shipped broken. Each test below
    // drives a behavior that handles its failure and returns normally.

    [Fact]
    public async Task ABotWhoseModelIsDown_BecomesFailing_ThoughItsBehaviorReturnsNormally()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var bot = await ModelBot(platform, "Failing bot", BotToken);
        platform.Models.Fail(new TemporarilyUnavailableError("provider down"), times: BotHealthTracker.FailureThreshold);

        await DeliverAll(bot, BotHealthTracker.FailureThreshold, TestContext.Current.CancellationToken);

        await WaitForStatus(bot, BotStatus.Failing);
    }

    [Fact]
    public async Task ABotWhoseModelIsDown_StaysFailing_AcrossFurtherUpdates()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var bot = await ModelBot(platform, "Failing bot", BotToken);
        platform.Models.Fail(new TemporarilyUnavailableError("provider down"), times: 20);
        await DeliverAll(bot, BotHealthTracker.FailureThreshold, TestContext.Current.CancellationToken);
        await WaitForStatus(bot, BotStatus.Failing);

        await DeliverAll(bot, 3, TestContext.Current.CancellationToken);

        // The one an unconditional RecordSuccess would break: each of these updates was handled without
        // throwing, so a router reading health from the behavior returning would clear the flag every time
        // and the outage would be invisible for as long as it lasted.
        Assert.Equal(nameof(BotStatus.Failing), (await bot.Current()).Status);
    }

    [Fact]
    public async Task ABotSeeingOnlyRefusalsThePlatformChose_IsNeverFlagged()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var bot = await ModelBot(platform, "Limited bot", BotToken);
        platform.Models.Fail(new RateLimitedError("held back by its own limit", RateLimitCeiling.Bot), times: 20);

        await DeliverAll(bot, BotHealthTracker.FailureThreshold * 2, TestContext.Current.CancellationToken);

        // A bot obeying a limit the operator configured is working as designed. Flagging it would make a
        // deliberate cost control indistinguishable from an outage — and at the platform ceiling, would flag
        // the entire fleet at once.
        Assert.Equal(nameof(BotStatus.Active), (await bot.Current()).Status);
    }

    [Fact]
    public async Task ABotAlreadyFlagged_IsNotCleared_ByRefusalsThePlatformChose()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var bot = await ModelBot(platform, "Limited bot", BotToken);
        platform.Models.Fail(new TemporarilyUnavailableError("provider down"), times: BotHealthTracker.FailureThreshold);
        await DeliverAll(bot, BotHealthTracker.FailureThreshold, TestContext.Current.CancellationToken);
        await WaitForStatus(bot, BotStatus.Failing);
        platform.Models.Fail(new RateLimitedError("held back by its own limit", RateLimitCeiling.Bot), times: 20);

        await DeliverAll(bot, 3, TestContext.Current.CancellationToken);

        // Neither a failure nor a success: nothing was learned about whether this bot can serve, so a flag
        // the operator is currently looking at must survive.
        Assert.Equal(nameof(BotStatus.Failing), (await bot.Current()).Status);
    }

    [Fact]
    public async Task ABotWhoseCredentialIsRejected_IsFlagged()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var bot = await ModelBot(platform, "Rejected bot", BotToken);
        platform.Models.RejectCredentials();

        await DeliverAll(bot, BotHealthTracker.FailureThreshold, TestContext.Current.CancellationToken);

        // A configuration fault, not an outage — but this bot cannot answer anyone, and the bots list is
        // where an operator finds that out.
        await WaitForStatus(bot, BotStatus.Failing);
    }

    [Fact]
    public async Task ABotWithNoCredentialAtEitherScope_IsFlagged()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        var bot = await ModelBot(platform, "Keyless bot", BotToken);

        await DeliverAll(bot, BotHealthTracker.FailureThreshold, TestContext.Current.CancellationToken);

        Assert.Empty(platform.Models.Calls);
        await WaitForStatus(bot, BotStatus.Failing);
    }

    [Fact]
    public async Task TheFailureAnOperatorIsShown_NamesItsCategory_AndCarriesNoSecretOrContent()
    {
        const string sentinelCredential = "sk-SENTINEL-CREDENTIAL";
        const string sentinelMessage = "SENTINEL-USER-MESSAGE";
        await using var platform = PlatformTestHost.Start();
        var behavior = platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(sentinelCredential);
        var bot = await ModelBot(platform, "Rejected bot", BotToken);
        platform.Models.RejectCredentials();

        var replies = await bot.DeliverAndAwaitReply(sentinelMessage, TestContext.Current.CancellationToken);

        // The category is carried by the type, and the scope names which of the two credentials to correct.
        // Neither the key nor what the user said belongs in the sentence describing that. (Logs and durable
        // stores are swept for the same sentinels by ModelSecretLeakTests.)
        var failure = Assert.IsType<InvalidCredentialError>(Assert.Single(behavior.Failures));
        Assert.Equal(CredentialScope.Platform, failure.Scope);
        foreach (var text in replies.Append(failure.Message))
        {
            Assert.DoesNotContain(sentinelCredential, text, StringComparison.Ordinal);
            Assert.DoesNotContain(sentinelMessage, text, StringComparison.Ordinal);
        }
    }

    // The two deadlines. They are the one thing an injected clock cannot stand in for — they are real timers,
    // so these tests tighten the host's values and wait on the effect rather than on a duration.

    [Fact]
    public async Task AnAttemptThatOutlivesItsDeadline_IsReportedAsTimedOut()
    {
        await using var platform = PlatformTestHost.Start(new PlatformTestSettings
        {
            AttemptTimeout = TimeSpan.FromMilliseconds(300),
            TotalBudget = TimeSpan.FromSeconds(5)
        });
        var behavior = platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var bot = await ModelBot(platform, "Slow bot", BotToken);
        platform.Models.Delay(TimeSpan.FromSeconds(30));

        await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);

        Assert.IsType<TimedOutError>(Assert.Single(behavior.Failures));
        Assert.Single(platform.Models.Calls);
    }

    [Fact]
    public async Task TheTotalBudget_BoundsTheOperation_WithRetriesStillUnspent()
    {
        await using var platform = PlatformTestHost.Start(new PlatformTestSettings
        {
            AttemptTimeout = TimeSpan.FromMilliseconds(200),
            TotalBudget = TimeSpan.FromMilliseconds(800)
        });
        var behavior = platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var bot = await ModelBot(platform, "Slow bot", OtherBotToken, maxRetries: 10);
        platform.Models.Delay(TimeSpan.FromSeconds(30));

        await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);

        // Ten retries at 200ms each, with a sleep between every pair, is what the retry count alone would
        // have allowed; the budget is what actually ends it.
        Assert.IsType<TimedOutError>(Assert.Single(behavior.Failures));
        Assert.InRange(platform.Models.Calls.Count, 1, 6);
    }

    [Fact]
    public async Task NoAnswer_ArrivesLate_AfterADeadlineHasPassed()
    {
        await using var platform = PlatformTestHost.Start(new PlatformTestSettings
        {
            AttemptTimeout = TimeSpan.FromMilliseconds(300),
            TotalBudget = TimeSpan.FromSeconds(5)
        });
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var bot = await ModelBot(platform, "Slow bot", BotToken);
        platform.Models.Delay(TimeSpan.FromSeconds(30));
        await bot.DeliverAndAwaitReply("too slow", TestContext.Current.CancellationToken);
        platform.Models.Delay(TimeSpan.Zero);
        platform.Models.Answer("the answer that did arrive in time");

        var replies = await bot.DeliverAndAwaitReply("in time", TestContext.Current.CancellationToken);

        // The negative is asserted only after a second, provably completed exchange: the abandoned attempt
        // had every opportunity to deliver a reply and produced none.
        Assert.Equal(["failed: TimedOutError", "the answer that did arrive in time"], replies);
    }

    [Fact]
    public async Task AnInFlightRequest_IsAbandoned_WhenTheBotIsDisabled()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential(PlatformCredential);
        var disabled = await ModelBot(platform, "Disabled mid-request", BotToken);
        var other = await ModelBot(platform, "Untouched", OtherBotToken);
        platform.Models.AnswerFor(other.Id, "the other bot's answer");
        platform.Models.Delay(TimeSpan.FromSeconds(30));
        await disabled.DeliverOk("hello");
        await platform.Models.WaitForCalls(1, TestContext.Current.CancellationToken);

        await platform.Admin.DisableBotOk(disabled.Id);

        // Nothing may come back from a bot that is no longer running. Proved against a bot that did answer
        // afterwards, so "no reply" is a fact about this bot rather than about the wait being too short.
        platform.Models.Delay(TimeSpan.Zero);
        await other.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);
        Assert.Empty(disabled.Client.SentMessages);
    }

    /// <summary>
    /// The eight a provider can actually produce. The ninth, <c>NotConfiguredError</c>, is raised before any
    /// provider call and is covered by <see cref="ModelSeamTests"/> and by the flagging test above.
    /// </summary>
    public static TheoryData<ModelError> ProviderFailures() =>
    [
        new InvalidCredentialError("the provider rejected the key", CredentialScope.Platform),
        new UnknownModelError("no such model", "gpt-4o-mini"),
        new RateLimitedError("the provider is throttling this account"),
        new TemporarilyUnavailableError("the provider could not be reached"),
        new TimedOutError("the provider did not answer in time"),
        new RefusedError("the model declined to answer"),
        new InputTooLongError("the submission was too long"),
        new UnsupportedResponseError("the model asked to call a tool")
    ];

    /// <summary>
    /// A bot on the model-calling behavior, configured and ready to be failed. <b>Retry is off by default</b>:
    /// a test about which category came back would otherwise be waiting out three backoffs per update, and
    /// asserting on the retry loop while it was at it.
    /// </summary>
    private static async Task<HostedBot> ModelBot(
        PlatformTestHost platform, string label, string token, int maxRetries = 0)
    {
        var bot = await platform.RegisterBot(label, ModelCallingBehavior.DefaultKey, token);
        await platform.ConfigureModel(bot.Id, new BotModelSettings("gpt-4o-mini", MaxRetries: maxRetries));

        return bot;
    }

    /// <summary>
    /// Delivers <paramref name="count"/> updates and waits until the bot has replied to all of them — the
    /// behavior answers on failure too, so a reply is the signal that an update has been fully handled and a
    /// following act never races the ones before it off the bus.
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

    private static Task WaitForStatus(HostedBot bot, BotStatus expected) =>
        Wait.Until(
            async () => (await bot.Current()).Status == expected.ToString(),
            () => $"bot {bot.Id} to be reported {expected}",
            TestContext.Current.CancellationToken);
}