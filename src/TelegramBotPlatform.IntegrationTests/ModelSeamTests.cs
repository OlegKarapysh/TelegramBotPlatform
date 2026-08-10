namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// A behavior asking for a completion, on the composed host.
/// <para>
/// Everything between the behavior and the provider port is production code here — the update router, the
/// bot scope, the seam, the orchestrator, the EF configuration and credential stores, and the real Data
/// Protection key ring the credential is encrypted with. Only the provider itself is scripted, so the
/// payoff assertion is a bot: an update goes in, and the model's answer comes back out of that bot's own
/// Telegram client.
/// </para>
/// </summary>
public sealed class ModelSeamTests
{
    private const string BotToken = "111:model-bot-token";
    private const string OtherBotToken = "222:other-model-bot-token";

    [Fact]
    public async Task ABehavior_GetsTheModelsAnswer_BackThroughItsOwnBotsClient()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        platform.Models.Answer("the model answered");
        await platform.SetPlatformCredential("sk-platform-default");
        var bot = await platform.RegisterBot("Model bot", ModelCallingBehavior.DefaultKey, BotToken);
        await platform.ConfigureModel(bot.Id, new BotModelSettings("gpt-4o-mini"));

        var replies = await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);

        Assert.Equal(["the model answered"], replies);
        var call = Assert.Single(platform.Models.Calls);
        Assert.Equal("gpt-4o-mini", call.Model);
        Assert.Equal([new ModelTurn(ModelTurnRole.User, "hello")], call.Turns);
        Assert.Equal(CredentialScope.Platform, call.CredentialScope);
    }

    [Fact]
    public async Task ABehavior_IsToldItIsNotConfigured_WhenTheBotHasNoModel()
    {
        await using var platform = PlatformTestHost.Start();
        var behavior = platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential("sk-platform-default");
        var bot = await platform.RegisterBot("Unconfigured bot", ModelCallingBehavior.DefaultKey, BotToken);

        await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);

        Assert.IsType<NotConfiguredError>(Assert.Single(behavior.Failures));
        Assert.Empty(platform.Models.Calls);
    }

    [Fact]
    public async Task ABehavior_IsToldItIsNotConfigured_WhenNoCredentialExistsAtEitherScope()
    {
        await using var platform = PlatformTestHost.Start();
        var behavior = platform.RegisterBehavior(new ModelCallingBehavior());
        var bot = await platform.RegisterBot("Keyless bot", ModelCallingBehavior.DefaultKey, BotToken);
        await platform.ConfigureModel(bot.Id, new BotModelSettings("gpt-4o-mini"));

        await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);

        Assert.IsType<NotConfiguredError>(Assert.Single(behavior.Failures));
        Assert.Empty(platform.Models.Calls);
    }

    [Fact]
    public async Task TwoBotsSharingOneBehavior_EachResolveTheirOwnConfiguration()
    {
        // The behavior instance is shared; the configuration is not. A seam that resolved anything from the
        // behavior rather than from the update's bot would pass every single-bot test above and fail here.
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential("sk-platform-default");
        var first = await platform.RegisterBot("First", ModelCallingBehavior.DefaultKey, BotToken);
        var second = await platform.RegisterBot("Second", ModelCallingBehavior.DefaultKey, OtherBotToken);
        await platform.ConfigureModel(first.Id, new BotModelSettings("first-model", Temperature: 0.1f));
        await platform.ConfigureModel(second.Id, new BotModelSettings("second-model", Temperature: 0.9f));
        platform.Models.AnswerFor(first.Id, "answer for the first");
        platform.Models.AnswerFor(second.Id, "answer for the second");

        await Task.WhenAll(
            first.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken),
            second.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken));

        var firstCall = Assert.Single(platform.Models.CallsFor(first.Id));
        var secondCall = Assert.Single(platform.Models.CallsFor(second.Id));
        Assert.Equal(("first-model", 0.1f), (firstCall.Model, firstCall.Temperature));
        Assert.Equal(("second-model", 0.9f), (secondCall.Model, secondCall.Temperature));
        Assert.Equal(["answer for the first"], first.Client.SentMessages);
        Assert.Equal(["answer for the second"], second.Client.SentMessages);
    }

    [Fact]
    public async Task TheOperatorsPrompt_ReplacesTheBehaviorsEntirely()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior { SystemPrompt = "the behavior's prompt" });
        await platform.SetPlatformCredential("sk-platform-default");
        var bot = await platform.RegisterBot("Model bot", ModelCallingBehavior.DefaultKey, BotToken);
        await platform.ConfigureModel(
            bot.Id, new BotModelSettings("gpt-4o-mini", SystemPrompt: "the operator's prompt"));

        await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);

        var call = Assert.Single(platform.Models.Calls);
        Assert.Equal("the operator's prompt", call.SystemPrompt);
        Assert.DoesNotContain(call.Turns, turn => turn.Content.Contains("prompt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheBehaviorsPrompt_IsUsed_WhenTheOperatorHasSetNone()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior { SystemPrompt = "the behavior's prompt" });
        await platform.SetPlatformCredential("sk-platform-default");
        var bot = await platform.RegisterBot("Model bot", ModelCallingBehavior.DefaultKey, BotToken);
        await platform.ConfigureModel(bot.Id, new BotModelSettings("gpt-4o-mini"));

        await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);

        Assert.Equal("the behavior's prompt", Assert.Single(platform.Models.Calls).SystemPrompt);
    }

    [Fact]
    public async Task ABotsOwnCredential_TakesPrecedence_OverThePlatformDefault()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.SetPlatformCredential("sk-platform-default");
        var onDefault = await platform.RegisterBot("On the default", ModelCallingBehavior.DefaultKey, BotToken);
        var withOwn = await platform.RegisterBot("With its own", ModelCallingBehavior.DefaultKey, OtherBotToken);
        await platform.ConfigureModel(onDefault.Id, new BotModelSettings("gpt-4o-mini"));
        await platform.ConfigureModel(withOwn.Id, new BotModelSettings("gpt-4o-mini"));
        await platform.SetBotCredential(withOwn.Id, "sk-this-bots-own");

        await Task.WhenAll(
            onDefault.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken),
            withOwn.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken));

        Assert.Equal(CredentialScope.Platform, Assert.Single(platform.Models.CallsFor(onDefault.Id)).CredentialScope);
        Assert.Equal(CredentialScope.Bot, Assert.Single(platform.Models.CallsFor(withOwn.Id)).CredentialScope);
    }
}