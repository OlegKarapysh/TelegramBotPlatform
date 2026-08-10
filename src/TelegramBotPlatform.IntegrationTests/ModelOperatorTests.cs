namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// The whole operator journey, through the real shipped sample: upload an LLM-backed extension, point a bot
/// at a model, message it, and reconfigure it while it runs.
/// <para>
/// The sample is uploaded as compiled bytes through the admin API and loaded by the real collectible
/// <c>AssemblyLoadContext</c>, so what these tests exercise is the extension path as well as the seam — a
/// behavior that references only the plugin SDK reaching a model, with the <c>Result&lt;ModelAnswer&gt;</c>
/// crossing that boundary on every call.
/// </para>
/// </summary>
public sealed class ModelOperatorTests
{
    private const string BotToken = "111:ai-chat-bot-token";
    private const string SecondBotToken = "222:second-ai-chat-bot-token";
    private const string ApiKey = "sk-the-platform-default";

    [Fact]
    public async Task AnUploadedLlmBehavior_AnswersFromTheModel_WithNoRestart()
    {
        await using var platform = PlatformTestHost.Start();
        await platform.Admin.SetPlatformCredentialOk(ApiKey);
        await platform.Admin.UploadBehaviorOk(AiSamplePlugin.FileName, AiSamplePlugin.Bytes);
        platform.Models.Answer("Photosynthesis, mostly.");

        var bot = await platform.Admin.RegisterBotWithModelOk(
            "Plant helper", AiSamplePlugin.BehaviorKey, BotToken, new ModelRequestBody("gpt-4o-mini"));

        var replies = await new HostedBot(platform, bot)
            .DeliverAndAwaitReply("How do leaves work?", TestContext.Current.CancellationToken);
        Assert.Equal(["Photosynthesis, mostly."], replies);
        var call = Assert.Single(platform.Models.Calls);
        Assert.Equal("gpt-4o-mini", call.Model);
        Assert.Equal([new ModelTurn(ModelTurnRole.User, "How do leaves work?")], call.Turns);
    }

    [Fact]
    public async Task ThePromptChangesHands_InAllThreeStates_WithNoRestartAndNoReUpload()
    {
        await using var platform = PlatformTestHost.Start();
        var bot = await UploadRegisterAndConfigure(platform);

        await bot.DeliverAndAwaitReply("one", TestContext.Current.CancellationToken);
        await platform.Admin.SetModelOk(bot.Id, new ModelRequestBody("gpt-4o-mini", SystemPrompt: "Be a pirate."));
        await bot.DeliverAndAwaitReply("two", TestContext.Current.CancellationToken);
        await platform.Admin.SetModelOk(bot.Id, new ModelRequestBody("gpt-4o-mini", SystemPrompt: "   "));
        await bot.DeliverAndAwaitReply("three", TestContext.Current.CancellationToken);

        // Never a blend in any of the three: the behavior's own prompt, then the operator's alone, then the
        // behavior's again — and clearing it is a whitespace prompt, which normalises to "unset".
        var prompts = platform.Models.CallsFor(bot.Id).Select(call => call.SystemPrompt).ToArray();
        Assert.Equal(3, prompts.Length);
        Assert.Contains("concise", prompts[0]!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Be a pirate.", prompts[1]);
        Assert.Contains("concise", prompts[2]!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AChangedModelAndLimit_TakeEffect_OnTheNextRequest()
    {
        await using var platform = PlatformTestHost.Start();
        var bot = await UploadRegisterAndConfigure(platform);

        await bot.DeliverAndAwaitReply("one", TestContext.Current.CancellationToken);
        var reconfigured = await platform.Admin.SetModelOk(
            bot.Id, new ModelRequestBody("gpt-4o", Temperature: 0.2f, RequestsPerMinute: 7));
        await bot.DeliverAndAwaitReply("two", TestContext.Current.CancellationToken);

        var calls = platform.Models.CallsFor(bot.Id);
        Assert.Equal(["gpt-4o-mini", "gpt-4o"], calls.Select(call => call.Model));
        Assert.Equal([null, 0.2f], calls.Select(call => call.Temperature));
        Assert.Equal(7, reconfigured.Effective.RequestsPerMinute);
    }

    [Fact]
    public async Task TheEffectiveBlock_ResolvesTheBotsOverrides_OverThePlatformDefaults()
    {
        await using var platform = PlatformTestHost.Start(
            new PlatformTestSettings { DefaultRequestsPerMinute = 42 });
        var bot = await UploadRegisterAndConfigure(platform);

        var configuration = await platform.Admin.SetModelOk(
            bot.Id, new ModelRequestBody("gpt-4o-mini", AnswerCharacterLimit: 99));

        // An operator debugging a limit needs the number that will be used, not a set of nulls to reconcile
        // against a configuration file by hand.
        Assert.Equal(99, configuration.Effective.AnswerCharacterLimit);
        Assert.Equal(42, configuration.Effective.RequestsPerMinute);
        Assert.Equal(TimeSpan.FromSeconds(2), configuration.Effective.AttemptTimeout);
    }

    [Fact]
    public async Task PromptSource_NamesTheOwner_InBothStates()
    {
        await using var platform = PlatformTestHost.Start();
        var bot = await UploadRegisterAndConfigure(platform);

        var behaviorOwned = await platform.Admin.GetModelOk(bot.Id);
        await platform.Admin.SetModelOk(bot.Id, new ModelRequestBody("gpt-4o-mini", SystemPrompt: "Be a pirate."));
        var operatorOwned = await platform.Admin.GetModelOk(bot.Id);

        // When the behavior owns it there is nothing to show — it is composed while an update is in flight —
        // so the note has to say that, or a bare null reads as "this bot has no instructions at all".
        Assert.Equal(nameof(PromptSource.Behavior), behaviorOwned.PromptSource);
        Assert.Null(behaviorOwned.SystemPrompt);
        Assert.Contains("cannot be shown", behaviorOwned.PromptSourceNote, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(nameof(PromptSource.Operator), operatorOwned.PromptSource);
        Assert.Equal("Be a pirate.", operatorOwned.SystemPrompt);
        Assert.Contains("discarded", operatorOwned.PromptSourceNote, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RegisteringAModelRequiringBehavior_WithNoConfiguration_IsRefused_AndCreatesNoBot()
    {
        await using var platform = PlatformTestHost.Start();
        await platform.Admin.SetPlatformCredentialOk(ApiKey);
        await platform.Admin.UploadBehaviorOk(AiSamplePlugin.FileName, AiSamplePlugin.Bytes);

        var response = await platform.Admin.RegisterBotWithModel(
            "Plant helper", AiSamplePlugin.BehaviorKey, BotToken, model: null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("requires model configuration", (await response.ReadError()).Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await platform.Admin.ListBots());
    }

    [Fact]
    public async Task RemovingTheConfiguration_ADependentBehaviorNeeds_IsRefused()
    {
        await using var platform = PlatformTestHost.Start();
        var bot = await UploadRegisterAndConfigure(platform);

        var response = await platform.Admin.RemoveModel(bot.Id);

        // Allowing it would leave the bot running and answering every update with "not configured" — which
        // reads as healthy from the operator's side until a user complains.
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.ReadError();
        Assert.Equal([bot.Id], error.Bots);
        Assert.Equal("gpt-4o-mini", (await platform.Admin.GetModelOk(bot.Id)).Model);
    }

    [Fact]
    public async Task RemovingTheConfiguration_IsAllowed_ForABehaviorThatDoesNotRequireOne()
    {
        await using var platform = PlatformTestHost.Start();
        await platform.Admin.SetPlatformCredentialOk(ApiKey);
        var bot = await platform.RegisterBot("Echo bot", "echo", BotToken);
        await platform.ConfigureModel(bot.Id, new BotModelSettings("gpt-4o-mini"));

        await platform.Admin.RemoveModelOk(bot.Id);

        Assert.Equal(HttpStatusCode.NotFound, (await platform.Admin.GetModel(bot.Id)).StatusCode);
    }

    [Fact]
    public async Task TheSamplesMemory_CarriesEarlierTurns_IntoWhatIsSubmitted()
    {
        await using var platform = PlatformTestHost.Start();
        var bot = await UploadRegisterAndConfigure(platform);

        foreach (var turn in new[] { "one", "two", "three", "four", "five" })
        {
            await bot.DeliverAndAwaitReply(turn, TestContext.Current.CancellationToken);
        }

        // Asserted on the SUBMITTED turns, never on the answer's wording: what the model says is the
        // provider's business, but what the platform was asked to send is the behavior's and is checkable.
        // The fifth request carries the whole conversation: each user message and the answer it drew, then
        // the new message. The platform contributed none of it — it keeps nothing between requests.
        var last = platform.Models.CallsFor(bot.Id)[^1];
        Assert.Equal(
            [
                "one", "the model answered",
                "two", "the model answered",
                "three", "the model answered",
                "four", "the model answered",
                "five"
            ],
            last.Turns.Select(turn => turn.Content));
        Assert.Equal(
            [ModelTurnRole.User, ModelTurnRole.Assistant, ModelTurnRole.User],
            last.Turns.Take(3).Select(turn => turn.Role));
    }

    [Fact]
    public async Task TwoChats_NeverSeeEachOthersHistory()
    {
        await using var platform = PlatformTestHost.Start();
        var bot = await UploadRegisterAndConfigure(platform);

        await platform.Anonymous.PostWebhook(bot.WebhookPath, bot.WebhookSecret, "from chat one", chatId: 1);
        await bot.Client.WaitForSentMessages(1, TestContext.Current.CancellationToken);
        await platform.Anonymous.PostWebhook(bot.WebhookPath, bot.WebhookSecret, "from chat two", chatId: 2);
        await bot.Client.WaitForSentMessages(2, TestContext.Current.CancellationToken);

        var second = platform.Models.CallsFor(bot.Id)[^1];
        Assert.Equal(["from chat two"], second.Turns.Select(turn => turn.Content));
    }

    [Fact]
    public async Task TheSample_ForgetsAChatsHistory_OnReset()
    {
        await using var platform = PlatformTestHost.Start();
        var bot = await UploadRegisterAndConfigure(platform);
        await bot.DeliverAndAwaitReply("remember this", TestContext.Current.CancellationToken);

        await bot.DeliverAndAwaitReply("/reset", TestContext.Current.CancellationToken);

        await bot.DeliverAndAwaitReply("fresh start", TestContext.Current.CancellationToken);
        Assert.Equal(["fresh start"], platform.Models.CallsFor(bot.Id)[^1].Turns.Select(turn => turn.Content));
    }

    [Fact]
    public async Task TwoBotsOnTheSameUploadedBehavior_KeepTheirOwnConfigurationAndHistory()
    {
        await using var platform = PlatformTestHost.Start();
        await platform.Admin.SetPlatformCredentialOk(ApiKey);
        await platform.Admin.UploadBehaviorOk(AiSamplePlugin.FileName, AiSamplePlugin.Bytes);
        var first = new HostedBot(platform, await platform.Admin.RegisterBotWithModelOk(
            "First", AiSamplePlugin.BehaviorKey, BotToken, new ModelRequestBody("first-model")));
        var second = new HostedBot(platform, await platform.Admin.RegisterBotWithModelOk(
            "Second", AiSamplePlugin.BehaviorKey, SecondBotToken, new ModelRequestBody("second-model")));

        await first.DeliverAndAwaitReply("to the first", TestContext.Current.CancellationToken);
        await second.DeliverAndAwaitReply("to the second", TestContext.Current.CancellationToken);

        // One behavior instance serves both bots, so anything it kept per-behavior rather than per-bot would
        // show up here as the second bot inheriting the first's conversation.
        Assert.Equal("first-model", Assert.Single(platform.Models.CallsFor(first.Id)).Model);
        var secondCall = Assert.Single(platform.Models.CallsFor(second.Id));
        Assert.Equal("second-model", secondCall.Model);
        Assert.Equal(["to the second"], secondCall.Turns.Select(turn => turn.Content));
    }

    /// <summary>The arrangement every test above shares: the sample uploaded, a bot registered against it with a model.</summary>
    private static async Task<HostedBot> UploadRegisterAndConfigure(PlatformTestHost platform)
    {
        await platform.Admin.SetPlatformCredentialOk(ApiKey);
        await platform.Admin.UploadBehaviorOk(AiSamplePlugin.FileName, AiSamplePlugin.Bytes);
        platform.Models.Answer("the model answered");

        var bot = await platform.Admin.RegisterBotWithModelOk(
            "Plant helper", AiSamplePlugin.BehaviorKey, BotToken, new ModelRequestBody("gpt-4o-mini"));

        return new HostedBot(platform, bot);
    }
}