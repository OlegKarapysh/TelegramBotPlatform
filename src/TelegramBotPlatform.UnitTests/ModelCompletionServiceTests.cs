using System.Text;
using FluentResults;
using TelegramBotPlatform.Application.Models;
using TelegramBotPlatform.Public;
using TelegramBotPlatform.Public.Bots;
using TelegramBotPlatform.Public.Models;

namespace TelegramBotPlatform.UnitTests;

/// <summary>
/// What the orchestrator resolves, what it builds from it, and how it reports the provider's outcome.
/// <para>
/// The bot's configuration and credential are the platform's to resolve, so the assertions below are mostly
/// about the <em>request that reached the provider</em> rather than about the answer: that request is the
/// whole contract between a behavior's submission and what the operator configured.
/// </para>
/// </summary>
public sealed class ModelCompletionServiceTests
{
    private const long BotId = 7;
    private const string ApiKey = "sk-platform-default";

    [Fact]
    public async Task Complete_SendsTheBotsConfiguredModel_AndTheSubmittedTurns()
    {
        var provider = new ScriptedModelProvider();
        provider.Answer("the model's answer");
        var service = CreateService(provider, Configured(new BotModelSettings("gpt-4o-mini")));

        var result = await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal("the model's answer", result.Value.Text);
        var call = Assert.Single(provider.Calls);
        Assert.Equal("gpt-4o-mini", call.Model);
        Assert.Equal([new ModelTurn(ModelTurnRole.User, "hello")], call.Turns);
    }

    [Fact]
    public async Task Complete_ReportsNotConfigured_WhenTheBotHasNoConfiguration()
    {
        var provider = new ScriptedModelProvider();
        var service = CreateService(provider, new FakeConfigurationStore());

        var result = await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.IsType<NotConfiguredError>(result.Errors.Single());
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task Complete_ReportsNotConfigured_WhenNoCredentialExistsAtEitherScope()
    {
        var provider = new ScriptedModelProvider();
        var service = CreateService(
            provider, Configured(new BotModelSettings("gpt-4o-mini")), credentials: new FakeCredentialStore());

        var result = await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.IsType<NotConfiguredError>(result.Errors.Single());
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task Complete_UsesTheBotsOwnCredential_OverThePlatformDefault()
    {
        var credentials = new FakeCredentialStore();
        credentials.SeedPlatform("sk-platform");
        credentials.SeedBot(BotId, "sk-this-bot");
        var provider = new ScriptedModelProvider();
        var service = CreateService(provider, Configured(new BotModelSettings("gpt-4o-mini")), credentials);

        await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.Equal(CredentialScope.Bot, Assert.Single(provider.Calls).CredentialScope);
    }

    [Fact]
    public async Task Complete_FallsBackToThePlatformCredential_WhenTheBotHasNone()
    {
        var credentials = new FakeCredentialStore();
        credentials.SeedPlatform("sk-platform");
        var provider = new ScriptedModelProvider();
        var service = CreateService(provider, Configured(new BotModelSettings("gpt-4o-mini")), credentials);

        await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.Equal(CredentialScope.Platform, Assert.Single(provider.Calls).CredentialScope);
    }

    [Fact]
    public async Task Complete_SendsTheBotsGenerationSettings()
    {
        var provider = new ScriptedModelProvider();
        var service = CreateService(
            provider, Configured(new BotModelSettings("gpt-4o-mini", Temperature: 0.25f, TopP: 0.9f)));

        await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        var call = Assert.Single(provider.Calls);
        Assert.Equal(0.25f, call.Temperature);
        Assert.Equal(0.9f, call.TopP);
    }

    [Fact]
    public async Task Complete_TakesGenerationSettingsOnlyFromConfiguration_NeverFromTheBehavior()
    {
        // The other half of the pair above, and the one worth pinning: ModelRequest has nowhere to put a
        // temperature, so a behavior cannot influence what a bot costs or how it is tuned. If that ever
        // becomes expressible, this test is where it should be noticed.
        var provider = new ScriptedModelProvider();
        var service = CreateService(provider, Configured(new BotModelSettings("gpt-4o-mini")));

        await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        var call = Assert.Single(provider.Calls);
        Assert.Null(call.Temperature);
        Assert.Null(call.TopP);
        Assert.DoesNotContain(
            typeof(ModelRequest).GetProperties(),
            property => property.Name is "Temperature" or "TopP" or "Model");
    }

    [Theory]
    [MemberData(nameof(ProviderFailures))]
    public async Task Complete_ReportsTheProvidersCategory_Unchanged(ModelError failure)
    {
        var provider = new ScriptedModelProvider();
        provider.Fail(failure);
        var service = CreateService(provider, Configured(new BotModelSettings("gpt-4o-mini")));

        var result = await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.True(result.IsFailed);
        Assert.Same(failure, result.Errors.Single());
    }

    [Fact]
    public async Task Complete_ReportsTheUsageTheProviderReported()
    {
        var provider = new ScriptedModelProvider();
        provider.Answer("answer", new ModelUsage(InputTokens: 41, OutputTokens: 12));
        var service = CreateService(provider, Configured(new BotModelSettings("gpt-4o-mini")));

        var result = await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.Equal(new ModelUsage(41, 12), result.Value.Usage);
    }

    // Prompt resolution: all four combinations, asserting that exactly one prompt reaches the provider and
    // that it is never a blend of the two. The binary is one line of production code and the single easiest
    // thing in this feature to "improve" into a merge, which is why each case is stated separately.

    [Fact]
    public async Task Prompt_IsTheOperators_WhenBothAreSet()
    {
        var provider = new ScriptedModelProvider();
        var service = CreateService(
            provider, Configured(new BotModelSettings("gpt-4o-mini", SystemPrompt: "operator prompt")));

        await service.Complete(BotId, Ask("hello", "behavior prompt"), TestContext.Current.CancellationToken);

        Assert.Equal("operator prompt", Assert.Single(provider.Calls).SystemPrompt);
    }

    [Fact]
    public async Task Prompt_IsTheOperators_WhenTheBehaviorSuppliesNone()
    {
        var provider = new ScriptedModelProvider();
        var service = CreateService(
            provider, Configured(new BotModelSettings("gpt-4o-mini", SystemPrompt: "operator prompt")));

        await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.Equal("operator prompt", Assert.Single(provider.Calls).SystemPrompt);
    }

    [Fact]
    public async Task Prompt_IsTheBehaviors_WhenTheOperatorHasSetNone()
    {
        var provider = new ScriptedModelProvider();
        var service = CreateService(provider, Configured(new BotModelSettings("gpt-4o-mini")));

        await service.Complete(BotId, Ask("hello", "behavior prompt"), TestContext.Current.CancellationToken);

        Assert.Equal("behavior prompt", Assert.Single(provider.Calls).SystemPrompt);
    }

    [Fact]
    public async Task Prompt_IsAbsent_WhenNeitherSuppliesOne()
    {
        var provider = new ScriptedModelProvider();
        var service = CreateService(provider, Configured(new BotModelSettings("gpt-4o-mini")));

        await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(provider.Calls).SystemPrompt);
    }

    [Fact]
    public async Task Prompt_IsNeverABlend_WhenTheOperatorOverridesTheBehaviors()
    {
        var provider = new ScriptedModelProvider();
        var service = CreateService(
            provider, Configured(new BotModelSettings("gpt-4o-mini", SystemPrompt: "operator prompt")));

        await service.Complete(BotId, Ask("hello", "behavior prompt"), TestContext.Current.CancellationToken);

        // The losing prompt is discarded in full — not appended, not prepended, and not smuggled in as a turn.
        var call = Assert.Single(provider.Calls);
        Assert.DoesNotContain("behavior prompt", call.SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain(call.Turns, turn => turn.Content.Contains("behavior prompt", StringComparison.Ordinal));
    }

    // Retry and the two deadlines. The categories decide whether another attempt is worth making; the
    // deadlines decide how long the whole thing may take, whatever the categories say.

    [Fact]
    public async Task Complete_DoesNotRetry_AFailureAnotherAttemptCouldNotFix()
    {
        var provider = new ScriptedModelProvider();
        provider.Fail(new InvalidCredentialError("rejected", CredentialScope.Platform), times: 10);
        var service = CreateService(
            provider, Configured(new BotModelSettings("gpt-4o-mini")), defaults: Defaults(maxRetries: 3));

        var result = await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.IsType<InvalidCredentialError>(result.Errors.Single());
        Assert.Single(provider.Calls);
    }

    [Fact]
    public async Task Complete_RetriesATransientFailure_AndReturnsTheAnswerThatFollows()
    {
        var provider = new ScriptedModelProvider();
        provider.Fail(new TemporarilyUnavailableError("provider down"));
        provider.Answer("the answer after the failure");
        var service = CreateService(
            provider, Configured(new BotModelSettings("gpt-4o-mini")), defaults: Defaults(maxRetries: 3));

        var result = await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.Equal("the answer after the failure", result.Value.Text);
        Assert.Equal(2, provider.Calls.Count);
    }

    [Fact]
    public async Task Complete_MakesTheFirstAttempt_PlusAtMostTheConfiguredRetries()
    {
        var provider = new ScriptedModelProvider();
        provider.Fail(new TemporarilyUnavailableError("provider down"), times: 10);
        var service = CreateService(
            provider, Configured(new BotModelSettings("gpt-4o-mini")), defaults: Defaults(maxRetries: 2));

        var result = await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.IsType<TemporarilyUnavailableError>(result.Errors.Single());
        Assert.Equal(3, provider.Calls.Count);
    }

    [Fact]
    public async Task Complete_TakesTheRetryCount_FromTheBotWhenItSetsOne()
    {
        var provider = new ScriptedModelProvider();
        provider.Fail(new TemporarilyUnavailableError("provider down"), times: 10);
        var service = CreateService(
            provider,
            Configured(new BotModelSettings("gpt-4o-mini", MaxRetries: 1)),
            defaults: Defaults(maxRetries: 5));

        await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.Equal(2, provider.Calls.Count);
    }

    [Fact]
    public async Task Complete_ReportsTimedOut_WhenAnAttemptOutlivesItsDeadline()
    {
        var provider = new ScriptedModelProvider();
        provider.Delay(TimeSpan.FromSeconds(30));
        var service = CreateService(
            provider,
            Configured(new BotModelSettings("gpt-4o-mini")),
            defaults: Defaults(attemptTimeout: TimeSpan.FromMilliseconds(100), totalBudget: TimeSpan.FromSeconds(30)));

        var result = await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.IsType<TimedOutError>(result.Errors.Single());
    }

    [Fact]
    public async Task Complete_StopsAtTheTotalBudget_WithRetriesStillUnspent()
    {
        var provider = new ScriptedModelProvider();
        provider.Delay(TimeSpan.FromSeconds(30));
        var service = CreateService(
            provider,
            Configured(new BotModelSettings("gpt-4o-mini")),
            defaults: Defaults(
                maxRetries: 10,
                attemptTimeout: TimeSpan.FromMilliseconds(100),
                totalBudget: TimeSpan.FromMilliseconds(400)));

        var result = await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        // The budget bounds the backoff as well as the work: 11 attempts at 100ms each, with a sleep between
        // every pair, is what the retry count alone would have allowed.
        Assert.IsType<TimedOutError>(result.Errors.Single());
        Assert.InRange(provider.Calls.Count, 1, 6);
    }

    [Fact]
    public async Task Complete_PropagatesCancellation_WhenTheUpdateItselfIsAbandoned()
    {
        var provider = new ScriptedModelProvider();
        provider.Delay(TimeSpan.FromSeconds(30));
        var service = CreateService(
            provider,
            Configured(new BotModelSettings("gpt-4o-mini")),
            defaults: Defaults(attemptTimeout: TimeSpan.FromSeconds(30), totalBudget: TimeSpan.FromSeconds(30)));
        using var abandoned = new CancellationTokenSource();
        abandoned.CancelAfter(TimeSpan.FromMilliseconds(50));

        var exception = await Record.ExceptionAsync(() => service.Complete(BotId, Ask("hello"), abandoned.Token));

        // Not a TimedOutError, and not a Result at all: an abandoned update has nobody left to report to, and
        // the difference between "this took too long" and "nobody is waiting" is one the caller must see.
        Assert.IsAssignableFrom<OperationCanceledException>(exception);
    }

    // The health verdict each outcome leaves behind. The seam does not touch BotHealthTracker — it records
    // here, and BotUpdateRouter decides, which is what keeps every health write in one place.

    [Fact]
    public async Task Complete_RecordsACountedFailure_WhenThePlatformCouldNotGetAnAnswer()
    {
        var health = new ModelHealthSignal();
        var provider = new ScriptedModelProvider();
        provider.Fail(new TemporarilyUnavailableError("provider down"));
        var service = CreateService(provider, Configured(new BotModelSettings("gpt-4o-mini")), health: health);

        await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.Equal(ModelHealthOutcome.CountedFailure, health.Outcome);
    }

    [Fact]
    public async Task Complete_RecordsACountedFailure_WhenTheBotIsNotConfigured()
    {
        var health = new ModelHealthSignal();
        var service = CreateService(new ScriptedModelProvider(), new FakeConfigurationStore(), health: health);

        await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        // A configuration fault rather than an outage, but the bot still cannot answer anyone — and the
        // health flag is the only place an operator sees that on the bots list.
        Assert.Equal(ModelHealthOutcome.CountedFailure, health.Outcome);
    }

    [Fact]
    public async Task Complete_RecordsACountedFailure_WhenNoCredentialExistsAtEitherScope()
    {
        var health = new ModelHealthSignal();
        var service = CreateService(
            new ScriptedModelProvider(),
            Configured(new BotModelSettings("gpt-4o-mini")),
            credentials: new FakeCredentialStore(),
            health: health);

        await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.Equal(ModelHealthOutcome.CountedFailure, health.Outcome);
    }

    [Fact]
    public async Task Complete_RecordsANotCountedFailure_WhenTheProviderRefusedOnContentGrounds()
    {
        var health = new ModelHealthSignal();
        var provider = new ScriptedModelProvider();
        provider.Fail(new RefusedError("declined"));
        var service = CreateService(provider, Configured(new BotModelSettings("gpt-4o-mini")), health: health);

        await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.Equal(ModelHealthOutcome.NotCounted, health.Outcome);
    }

    [Fact]
    public async Task Complete_RecordsSuccess_WhenTheAnswerArrives()
    {
        var health = new ModelHealthSignal();
        var service = CreateService(
            new ScriptedModelProvider(), Configured(new BotModelSettings("gpt-4o-mini")), health: health);

        await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.True(health.Succeeded);
        Assert.Equal(ModelHealthOutcome.None, health.Outcome);
    }

    [Fact]
    public async Task Complete_RecordsSuccess_WhenARetryRecoveredFromATransientFailure()
    {
        var health = new ModelHealthSignal();
        var provider = new ScriptedModelProvider();
        provider.Fail(new TemporarilyUnavailableError("provider down"));
        var service = CreateService(
            provider,
            Configured(new BotModelSettings("gpt-4o-mini")),
            health: health,
            defaults: Defaults(maxRetries: 3));

        await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        // Only the outcome the caller was given is recorded. Counting the attempt that lost would flag bots
        // that the very mechanism built to recover them has just recovered.
        Assert.True(health.Succeeded);
        Assert.Equal(ModelHealthOutcome.None, health.Outcome);
    }

    // Bounding the submission on the way in and the answer on the way out. Both are in characters, and
    // deliberately so: a token-based bound would need a chars-per-token ratio this feature refuses to carry.

    [Fact]
    public async Task Complete_DropsWholeOldestTurns_UntilTheSubmissionFits()
    {
        var provider = new ScriptedModelProvider();
        var service = CreateService(
            provider,
            Configured(new BotModelSettings("gpt-4o-mini")),
            defaults: Defaults(contextCharacterLimit: 25));

        var result = await service.Complete(
            BotId,
            new ModelRequest([Turn("oldest, ten"), Turn("middle, ten"), Turn("newest, ten")]),
            TestContext.Current.CancellationToken);

        // Two of the three fit; the oldest goes, whole, and the behavior is told the submission was reduced.
        Assert.True(result.Value.SubmissionReduced);
        Assert.Equal([Turn("middle, ten"), Turn("newest, ten")], Assert.Single(provider.Calls).Turns);
    }

    [Fact]
    public async Task Complete_NeverTruncatesATurn_ToMakeItFit()
    {
        var provider = new ScriptedModelProvider();
        var service = CreateService(
            provider,
            Configured(new BotModelSettings("gpt-4o-mini")),
            defaults: Defaults(contextCharacterLimit: 30));

        await service.Complete(
            BotId,
            new ModelRequest([Turn("first turn, twenty-two"), Turn("second turn, twenty-three")]),
            TestContext.Current.CancellationToken);

        // A turn cut mid-content would reach the model saying something its author did not, which is worse
        // than not sending it at all.
        var sent = Assert.Single(provider.Calls).Turns;
        Assert.All(sent, turn => Assert.Contains(turn, (IReadOnlyList<ModelTurn>)
            [Turn("first turn, twenty-two"), Turn("second turn, twenty-three")]));
    }

    [Fact]
    public async Task Complete_ReportsNotReduced_WhenEverythingFits()
    {
        var provider = new ScriptedModelProvider();
        var service = CreateService(
            provider, Configured(new BotModelSettings("gpt-4o-mini")), defaults: Defaults(contextCharacterLimit: 8000));

        var result = await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.False(result.Value.SubmissionReduced);
    }

    [Fact]
    public async Task Complete_CountsTheSystemPrompt_AgainstTheContextBound()
    {
        var provider = new ScriptedModelProvider();
        var service = CreateService(
            provider,
            Configured(new BotModelSettings("gpt-4o-mini", SystemPrompt: new string('p', 20))),
            defaults: Defaults(contextCharacterLimit: 40));

        var result = await service.Complete(
            BotId,
            new ModelRequest([Turn("oldest, ten"), Turn("newest, ten")]),
            TestContext.Current.CancellationToken);

        // The prompt is inside the number, not beside it — an operator who cannot see it in the bound cannot
        // set the bound.
        Assert.True(result.Value.SubmissionReduced);
        Assert.Equal([Turn("newest, ten")], Assert.Single(provider.Calls).Turns);
    }

    [Theory]
    [InlineData(PromptSource.Operator)]
    [InlineData(PromptSource.Behavior)]
    public async Task Complete_FailsLocally_WhenThePromptAloneExceedsTheBound(PromptSource source)
    {
        var tooLong = new string('p', 200);
        var provider = new ScriptedModelProvider();
        var settings = source == PromptSource.Operator
            ? new BotModelSettings("gpt-4o-mini", SystemPrompt: tooLong)
            : new BotModelSettings("gpt-4o-mini");
        var service = CreateService(provider, Configured(settings), defaults: Defaults(contextCharacterLimit: 50));

        var result = await service.Complete(
            BotId,
            new ModelRequest([Turn("hello")], source == PromptSource.Behavior ? tooLong : null),
            TestContext.Current.CancellationToken);

        // Naming the owner is the whole point: with two possible prompt owners and the behavior's text not
        // displayable in advance, a bare "too long" leaves an operator shortening their own prompt on a bot
        // that has none.
        var failure = Assert.IsType<InputTooLongError>(result.Errors.Single());
        Assert.Equal(source, failure.Source);
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task Complete_BoundsTheAnswer_AndSaysSo()
    {
        var provider = new ScriptedModelProvider();
        provider.Answer(new string('a', 100));
        var service = CreateService(
            provider, Configured(new BotModelSettings("gpt-4o-mini")), defaults: Defaults(answerCharacterLimit: 40));

        var result = await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.True(result.Value.AnswerBounded);
        Assert.Equal(40, result.Value.Text.Length);
    }

    [Fact]
    public async Task Complete_ReportsAnUnboundedAnswer_WhenItFitsWhole()
    {
        var provider = new ScriptedModelProvider();
        provider.Answer("a short answer");
        var service = CreateService(
            provider, Configured(new BotModelSettings("gpt-4o-mini")), defaults: Defaults(answerCharacterLimit: 40));

        var result = await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        Assert.False(result.Value.AnswerBounded);
        Assert.Equal("a short answer", result.Value.Text);
    }

    // Rate limiting and metering, as the orchestrator wires them: checked before each call, recorded after.

    [Fact]
    public async Task Complete_RefusesWithoutCallingTheProvider_WhenTheBotIsAtItsLimit()
    {
        var provider = new ScriptedModelProvider();
        var defaults = Defaults(requestsPerMinute: 1);
        var limiter = new ModelRateLimiter(new TestTimeProvider(), defaults);
        var service = CreateService(
            provider, Configured(new BotModelSettings("gpt-4o-mini")), defaults: defaults, rateLimiter: limiter);
        await service.Complete(BotId, Ask("first"), TestContext.Current.CancellationToken);

        var result = await service.Complete(BotId, Ask("second"), TestContext.Current.CancellationToken);

        var failure = Assert.IsType<RateLimitedError>(result.Errors.Single());
        Assert.Equal(RateLimitCeiling.Bot, failure.Ceiling);
        Assert.Single(provider.Calls);
    }

    [Fact]
    public async Task Complete_StopsWithRetriesUnspent_WhenTheLimiterRefuses()
    {
        var provider = new ScriptedModelProvider();
        provider.Fail(new TemporarilyUnavailableError("provider down"), times: 10);
        var defaults = Defaults(maxRetries: 5, requestsPerMinute: 2);
        var limiter = new ModelRateLimiter(new TestTimeProvider(), defaults);
        var service = CreateService(
            provider, Configured(new BotModelSettings("gpt-4o-mini")), defaults: defaults, rateLimiter: limiter);

        var result = await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        // Two attempts spend the allowance; the third is refused before the port is touched, and that ends
        // the operation with three retries still unspent rather than burning them on certain refusals.
        Assert.IsType<RateLimitedError>(result.Errors.Single());
        Assert.Equal(2, provider.Calls.Count);
    }

    [Fact]
    public async Task Complete_MetersEveryAttempt_IncludingTheOnesThatFailed()
    {
        var provider = new ScriptedModelProvider();
        provider.Fail(new TemporarilyUnavailableError("provider down"), times: 2);
        provider.Answer("an answer", new ModelUsage(InputTokens: 11, OutputTokens: 7));
        var usage = new FakeUsageStore();
        var service = CreateService(
            provider,
            Configured(new BotModelSettings("gpt-4o-mini")),
            defaults: Defaults(maxRetries: 3),
            usage: usage);

        await service.Complete(BotId, Ask("hello"), TestContext.Current.CancellationToken);

        // Three attempts, three writes — and the two that failed carry zero rather than an estimate, because
        // the token figures are the ones reconciled against an invoice.
        Assert.Equal(
            [(BotId, "Bot 7", 0L, 0L), (BotId, "Bot 7", 0L, 0L), (BotId, "Bot 7", 11L, 7L)],
            usage.Recorded);
    }

    [Fact]
    public async Task Complete_MetersNothing_WhenTheLimiterRefusedBeforeAnyCall()
    {
        var provider = new ScriptedModelProvider();
        var defaults = Defaults(requestsPerMinute: 1);
        var limiter = new ModelRateLimiter(new TestTimeProvider(), defaults);
        var usage = new FakeUsageStore();
        var service = CreateService(
            provider,
            Configured(new BotModelSettings("gpt-4o-mini")),
            defaults: defaults,
            rateLimiter: limiter,
            usage: usage);
        await service.Complete(BotId, Ask("first"), TestContext.Current.CancellationToken);

        await service.Complete(BotId, Ask("second"), TestContext.Current.CancellationToken);

        // A refusal is not an attempt. Counting it would make the request count disagree with the number of
        // calls the platform actually made, which is the one thing that figure means.
        Assert.Single(usage.Recorded);
    }

    public static TheoryData<ModelError> ProviderFailures() =>
    [
        new InvalidCredentialError("bad key", CredentialScope.Platform),
        new UnknownModelError("no such model", "gpt-4o-mini"),
        new RateLimitedError("provider throttled"),
        new TemporarilyUnavailableError("provider down"),
        new TimedOutError("too slow"),
        new RefusedError("declined"),
        new InputTooLongError("too long"),
        new UnsupportedResponseError("tool call")
    ];

    private static ModelRequest Ask(string text, string? systemPrompt = null) =>
        new([new ModelTurn(ModelTurnRole.User, text)], systemPrompt);

    private static ModelTurn Turn(string content) => new(ModelTurnRole.User, content);

    private static FakeConfigurationStore Configured(BotModelSettings settings)
    {
        var store = new FakeConfigurationStore();
        store.Seed(BotId, settings);

        return store;
    }

    /// <summary>
    /// The platform fallbacks these tests run against. <b>No retries by default</b>, deliberately: a test
    /// about which category came back would otherwise be quietly asserting on the retry loop too, and the
    /// transient rows of the mapping theory would pass only because a second attempt succeeded. The retry
    /// tests below say what they want.
    /// </summary>
    private static ModelDefaults Defaults(
        int maxRetries = 0,
        TimeSpan? attemptTimeout = null,
        TimeSpan? totalBudget = null,
        int contextCharacterLimit = 8000,
        int answerCharacterLimit = 2000,
        int requestsPerMinute = 1000,
        int platformRequestsPerMinute = 1000) =>
        new(platformRequestsPerMinute,
            requestsPerMinute,
            contextCharacterLimit,
            answerCharacterLimit,
            attemptTimeout ?? TimeSpan.FromSeconds(30),
            totalBudget ?? TimeSpan.FromSeconds(60),
            maxRetries);

    private static ModelCompletionService CreateService(
        ScriptedModelProvider provider,
        FakeConfigurationStore configurations,
        FakeCredentialStore? credentials = null,
        ModelHealthSignal? health = null,
        ModelDefaults? defaults = null,
        ModelRateLimiter? rateLimiter = null,
        FakeUsageStore? usage = null)
    {
        if (credentials is null)
        {
            credentials = new FakeCredentialStore();
            credentials.SeedPlatform(ApiKey);
        }

        // The real credential service, not a stand-in for it: resolution order and decryption are part of
        // what "the request the provider received" depends on, so they belong inside the unit under test
        // rather than being faked away above it. The rate limiter and usage service are real for the same
        // reason — only the two edges, the provider and the stores, are stood in for.
        var credentialService = new ModelCredentialService(
            credentials, new AlwaysFindsTheBotRegistry(), new FakeTokenProtector());
        var resolved = defaults ?? Defaults();

        return new ModelCompletionService(
            configurations,
            credentialService,
            provider,
            rateLimiter ?? new ModelRateLimiter(new TestTimeProvider(), resolved),
            new ModelUsageService(usage ?? new FakeUsageStore(), new AlwaysFindsTheBotRegistry()),
            health ?? new ModelHealthSignal(),
            resolved);
    }

    /// <summary>Records what was metered, so a test can count attempts and read the tokens they carried.</summary>
    private sealed class FakeUsageStore : IModelUsageStore
    {
        public List<(long BotId, string Label, long InputTokens, long OutputTokens)> Recorded { get; } = [];

        public Task Record(
            long botId, string botLabel, long inputTokens, long outputTokens,
            CancellationToken cancellationToken = default)
        {
            Recorded.Add((botId, botLabel, inputTokens, outputTokens));

            return Task.CompletedTask;
        }

        public Task<BotModelUsage?> Get(long botId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<BotModelUsage>> List(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task MarkBotRemoved(long botId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<int> PurgeCompletedMonths(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeConfigurationStore : IModelConfigurationStore
    {
        private readonly Dictionary<long, BotModelConfiguration> _configurations = new();

        public void Seed(long botId, BotModelSettings settings) =>
            _configurations[botId] = new BotModelConfiguration(botId, settings, DateTime.UtcNow, DateTime.UtcNow);

        public Task<BotModelConfiguration?> Get(long botId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_configurations.GetValueOrDefault(botId));

        public Task<BotModelConfiguration> Set(
            long botId, BotModelSettings settings, CancellationToken cancellationToken = default)
        {
            Seed(botId, settings);

            return Task.FromResult(_configurations[botId]);
        }

        public Task<bool> Remove(long botId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_configurations.Remove(botId));
    }

    private sealed class FakeCredentialStore : IModelCredentialStore
    {
        private readonly Dictionary<long, byte[]> _byBot = new();
        private byte[]? _platform;

        public void SeedPlatform(string apiKey) => _platform = Encoding.UTF8.GetBytes(apiKey);

        public void SeedBot(long botId, string apiKey) => _byBot[botId] = Encoding.UTF8.GetBytes(apiKey);

        public Task<StoredModelCredential?> Resolve(long botId, CancellationToken cancellationToken = default)
        {
            if (_byBot.TryGetValue(botId, out var own))
            {
                return Task.FromResult<StoredModelCredential?>(
                    new StoredModelCredential(CredentialScope.Bot, own, DateTime.UtcNow));
            }

            return Task.FromResult(_platform is null
                ? null
                : new StoredModelCredential(CredentialScope.Platform, _platform, DateTime.UtcNow));
        }

        public Task<StoredModelCredential?> GetPlatform(CancellationToken cancellationToken = default) =>
            Task.FromResult(_platform is null
                ? null
                : new StoredModelCredential(CredentialScope.Platform, _platform, DateTime.UtcNow));

        public Task SetPlatform(byte[] encryptedValue, CancellationToken cancellationToken = default)
        {
            _platform = encryptedValue;

            return Task.CompletedTask;
        }

        public Task SetForBot(long botId, byte[] encryptedValue, CancellationToken cancellationToken = default)
        {
            _byBot[botId] = encryptedValue;

            return Task.CompletedTask;
        }

        public Task<bool> RemovePlatform(CancellationToken cancellationToken = default)
        {
            var had = _platform is not null;
            _platform = null;

            return Task.FromResult(had);
        }

        public Task<bool> RemoveForBot(long botId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_byBot.Remove(botId));
    }

    private sealed class FakeTokenProtector : ITokenProtector
    {
        public byte[] Protect(string plaintextToken) => Encoding.UTF8.GetBytes(plaintextToken);

        public string Unprotect(byte[] protectedToken) => Encoding.UTF8.GetString(protectedToken);
    }

    /// <summary>
    /// The registry the credential service consults, present only because it is a constructor argument.
    /// Nothing on the completion path reads it — it exists for the write-side "you cannot scope a credential
    /// to a bot that does not exist" rule, which <c>ModelCredentialServiceTests</c> covers.
    /// </summary>
    private sealed class AlwaysFindsTheBotRegistry : IBotRegistry
    {
        public Task<BotRegistration?> Get(long botId, CancellationToken cancellationToken = default) =>
            Task.FromResult<BotRegistration?>(new BotRegistration(
                botId, botId, null, $"Bot {botId}", "echo", BotStatus.Active, DateTime.UtcNow, DateTime.UtcNow));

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