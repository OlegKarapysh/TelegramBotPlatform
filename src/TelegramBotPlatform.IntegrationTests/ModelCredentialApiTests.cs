namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// Managing provider credentials at both scopes, on a running platform.
/// <para>
/// The payoff assertion is a bot rather than a status code: two bots on two different credentials answer at
/// the same time, each provably through its own — read off the scope the provider recorded, which is the
/// one thing about a credential the test suite is allowed to see.
/// </para>
/// </summary>
public sealed class ModelCredentialApiTests
{
    private const string BotToken = "111:credential-bot-token";
    private const string OtherBotToken = "222:other-credential-bot-token";
    private const string PlatformKey = "sk-the-platform-default";
    private const string BotKey = "sk-this-bots-own";

    [Fact]
    public async Task TwoBotsOnTwoScopes_BothAnswer_EachThroughItsOwnCredential()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.Admin.SetPlatformCredentialOk(PlatformKey);
        var onDefault = await platform.RegisterBot("On the default", ModelCallingBehavior.DefaultKey, BotToken);
        var withOwn = await platform.RegisterBot("With its own", ModelCallingBehavior.DefaultKey, OtherBotToken);
        await platform.ConfigureModel(onDefault.Id, new BotModelSettings("gpt-4o-mini"));
        await platform.ConfigureModel(withOwn.Id, new BotModelSettings("gpt-4o-mini"));
        await platform.Admin.SetBotCredentialOk(withOwn.Id, BotKey);
        platform.Models.AnswerFor(onDefault.Id, "answered on the default");
        platform.Models.AnswerFor(withOwn.Id, "answered on its own");

        await Task.WhenAll(
            onDefault.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken),
            withOwn.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken));

        Assert.Equal(CredentialScope.Platform, Assert.Single(platform.Models.CallsFor(onDefault.Id)).CredentialScope);
        Assert.Equal(CredentialScope.Bot, Assert.Single(platform.Models.CallsFor(withOwn.Id)).CredentialScope);
        Assert.Equal(["answered on the default"], onDefault.Client.SentMessages);
        Assert.Equal(["answered on its own"], withOwn.Client.SentMessages);
    }

    [Fact]
    public async Task ReplacingACredential_TakesEffect_OnTheNextRequest_WithNoRestart()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.Admin.SetPlatformCredentialOk(PlatformKey);
        var bot = await platform.RegisterBot("Model bot", ModelCallingBehavior.DefaultKey, BotToken);
        await platform.ConfigureModel(bot.Id, new BotModelSettings("gpt-4o-mini"));
        await bot.DeliverAndAwaitReply("first", TestContext.Current.CancellationToken);

        await platform.Admin.SetBotCredentialOk(bot.Id, BotKey);

        await bot.DeliverAndAwaitReply("second", TestContext.Current.CancellationToken);
        Assert.Equal(
            [CredentialScope.Platform, CredentialScope.Bot],
            platform.Models.CallsFor(bot.Id).Select(call => call.CredentialScope));
    }

    [Fact]
    public async Task RemovingABotsCredential_FallsItBack_ToThePlatformDefault()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.Admin.SetPlatformCredentialOk(PlatformKey);
        var bot = await platform.RegisterBot("Model bot", ModelCallingBehavior.DefaultKey, BotToken);
        await platform.ConfigureModel(bot.Id, new BotModelSettings("gpt-4o-mini"));
        await platform.Admin.SetBotCredentialOk(bot.Id, BotKey);
        await bot.DeliverAndAwaitReply("first", TestContext.Current.CancellationToken);

        await platform.Admin.RemoveBotCredentialOk(bot.Id);

        await bot.DeliverAndAwaitReply("second", TestContext.Current.CancellationToken);
        Assert.Equal(
            [CredentialScope.Bot, CredentialScope.Platform],
            platform.Models.CallsFor(bot.Id).Select(call => call.CredentialScope));
    }

    [Fact]
    public async Task RemovingThePlatformDefault_StopsTheBotsRelyingOnIt_AndLeavesTheRestAlone()
    {
        await using var platform = PlatformTestHost.Start();
        var behavior = platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.Admin.SetPlatformCredentialOk(PlatformKey);
        var onDefault = await platform.RegisterBot("On the default", ModelCallingBehavior.DefaultKey, BotToken);
        var withOwn = await platform.RegisterBot("With its own", ModelCallingBehavior.DefaultKey, OtherBotToken);
        await platform.ConfigureModel(onDefault.Id, new BotModelSettings("gpt-4o-mini"));
        await platform.ConfigureModel(withOwn.Id, new BotModelSettings("gpt-4o-mini"));
        await platform.Admin.SetBotCredentialOk(withOwn.Id, BotKey);

        await platform.Admin.RemovePlatformCredentialOk();

        await onDefault.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);
        await withOwn.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);
        Assert.IsType<NotConfiguredError>(Assert.Single(behavior.Failures));
        Assert.Equal(CredentialScope.Bot, Assert.Single(platform.Models.CallsFor(withOwn.Id)).CredentialScope);
    }

    [Fact]
    public async Task AReadBack_ReportsTheRungThatWouldAnswer()
    {
        await using var platform = PlatformTestHost.Start();
        await platform.Admin.SetPlatformCredentialOk(PlatformKey);
        var onDefault = await platform.RegisterBot("On the default", "echo", BotToken);
        var withOwn = await platform.RegisterBot("With its own", "echo", OtherBotToken);
        await platform.Admin.SetBotCredentialOk(withOwn.Id, BotKey);

        var (platformStatus, defaultStatus, ownStatus) = (
            await platform.Admin.GetPlatformCredentialOk(),
            await platform.Admin.GetBotCredentialOk(onDefault.Id),
            await platform.Admin.GetBotCredentialOk(withOwn.Id));

        Assert.Equal(new CredentialResponse(true, nameof(CredentialScope.Platform), platformStatus.UpdatedAt), platformStatus);
        Assert.Equal(nameof(CredentialScope.Platform), defaultStatus.Scope);
        Assert.Equal(nameof(CredentialScope.Bot), ownStatus.Scope);
    }

    [Fact]
    public async Task AReadBack_ReportsNothingConfigured_WhenNeitherScopeHasOne()
    {
        await using var platform = PlatformTestHost.Start();
        var bot = await platform.RegisterBot("Keyless", "echo", BotToken);

        var status = await platform.Admin.GetBotCredentialOk(bot.Id);

        Assert.Equal(new CredentialResponse(false, null, null), status);
    }

    [Fact]
    public async Task SettingACredential_ForABotThatDoesNotExist_IsRefused()
    {
        await using var platform = PlatformTestHost.Start();

        var response = await platform.Admin.SetBotCredential(999, BotKey);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SettingABlankCredential_IsRefused(string apiKey)
    {
        await using var platform = PlatformTestHost.Start();

        var response = await platform.Admin.SetPlatformCredential(apiKey);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task NoCredentialRoute_EverContactsTheProvider()
    {
        // Configuring must not depend on the provider being up. A verify-on-write would be the natural
        // "helpful" addition here and would quietly make an operator unable to set a key during an outage,
        // which is precisely when they most need to.
        await using var platform = PlatformTestHost.Start();
        var bot = await platform.RegisterBot("Model bot", "echo", BotToken);

        await platform.Admin.SetPlatformCredentialOk(PlatformKey);
        await platform.Admin.SetBotCredentialOk(bot.Id, BotKey);
        await platform.Admin.GetPlatformCredentialOk();
        await platform.Admin.GetBotCredentialOk(bot.Id);
        await platform.Admin.RemoveBotCredentialOk(bot.Id);
        await platform.Admin.RemovePlatformCredentialOk();

        Assert.Empty(platform.Models.Calls);
    }

    [Fact]
    public async Task NoCredentialRoute_EverReturnsTheConfiguredKey()
    {
        await using var platform = PlatformTestHost.Start();
        var bot = await platform.RegisterBot("Model bot", "echo", BotToken);
        await platform.Admin.SetPlatformCredentialOk(PlatformKey);
        await platform.Admin.SetBotCredentialOk(bot.Id, BotKey);

        var answers = await Task.WhenAll(
            Answer(platform.Admin.SetPlatformCredential(PlatformKey)),
            Answer(platform.Admin.SetBotCredential(bot.Id, BotKey)),
            Answer(platform.Admin.GetPlatformCredential()),
            Answer(platform.Admin.GetBotCredential(bot.Id)),
            Answer(platform.Admin.RemoveBotCredential(bot.Id)),
            Answer(platform.Admin.RemovePlatformCredential()));

        // Regression: this asserted on bodies alone, which every route could satisfy while answering 500 —
        // a failure body carries no key either. Six routes contending for two rows is also exactly the shape
        // that made the stores' read-modify-write throw, so the status check is what catches that returning.
        Assert.All(
            answers, answer => Assert.True(answer.Succeeded, $"{answer.Route} answered {answer.Status}: {answer.Body}"));
        Assert.All(answers, answer => Assert.DoesNotContain(PlatformKey, answer.Body, StringComparison.Ordinal));
        Assert.All(answers, answer => Assert.DoesNotContain(BotKey, answer.Body, StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoServiceReachableFromABehavior_ReturnsAConfiguredCredentialValue()
    {
        // The other half of the SDK-surface test, now that credentials actually exist: not only is there no
        // TYPE a behavior could name to reach the credential store, there is no configured VALUE coming
        // back out of the two model services it could resolve by name from the container.
        await using var platform = PlatformTestHost.Start();
        var bot = await platform.RegisterBot("Model bot", "echo", BotToken);
        await platform.Admin.SetPlatformCredentialOk(PlatformKey);
        await platform.Admin.SetBotCredentialOk(bot.Id, BotKey);

        await platform.InScope(async services =>
        {
            var status = await services.GetRequiredService<ModelCredentialService>()
                .BotStatus(bot.Id, TestContext.Current.CancellationToken);

            Assert.Equal(CredentialScope.Bot, status.Scope);
            Assert.DoesNotContain(
                typeof(CredentialStatus).GetProperties(),
                property => property.PropertyType == typeof(string) || property.PropertyType == typeof(byte[]));
            Assert.Null(services.GetService<IModelCompletion>()!.GetType()
                .GetProperties()
                .FirstOrDefault(property => property.Name.Contains("Key", StringComparison.OrdinalIgnoreCase)));
        });
    }

    [Fact]
    public async Task AnInvalidCredential_NamesTheScopeThatWasUsed()
    {
        // With two credentials present, "your key was rejected" is not actionable on its own — nothing
        // verifies a key at the write, so this failure is the only place an operator learns which of the
        // two to correct.
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.Admin.SetPlatformCredentialOk(PlatformKey);
        var onDefault = await platform.RegisterBot("On the default", ModelCallingBehavior.DefaultKey, BotToken);
        var withOwn = await platform.RegisterBot("With its own", ModelCallingBehavior.DefaultKey, OtherBotToken);
        await platform.ConfigureModel(onDefault.Id, new BotModelSettings("gpt-4o-mini"));
        await platform.ConfigureModel(withOwn.Id, new BotModelSettings("gpt-4o-mini"));
        await platform.Admin.SetBotCredentialOk(withOwn.Id, BotKey);
        platform.Models.RejectCredentials();

        await Task.WhenAll(
            onDefault.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken),
            withOwn.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken));

        Assert.Equal([$"failed: {nameof(InvalidCredentialError)}(Platform)"], onDefault.Client.SentMessages);
        Assert.Equal([$"failed: {nameof(InvalidCredentialError)}(Bot)"], withOwn.Client.SentMessages);
    }

    private static async Task<CredentialAnswer> Answer(Task<HttpResponseMessage> request)
    {
        var response = await request;

        return new CredentialAnswer(
            $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.AbsolutePath}",
            (int)response.StatusCode,
            response.IsSuccessStatusCode,
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>What a credential route answered, kept whole so a leak and a failure are both assertable.</summary>
    private sealed record CredentialAnswer(string Route, int Status, bool Succeeded, string Body);
}