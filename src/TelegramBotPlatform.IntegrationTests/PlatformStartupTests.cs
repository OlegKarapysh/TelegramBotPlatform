using TelegramBotPlatform.Application;

namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// What the host has to have done <em>before</em> it serves its first request, and what it must refuse to
/// start at all for. These properties are startup ordering, so nothing below the host level can check them.
/// </summary>
public sealed class PlatformStartupTests
{
    [Fact]
    public async Task Health_IsServed_WithoutAnAdminKey()
    {
        await using var platform = PlatformTestHost.Start();

        var response = await platform.Anonymous.GetAsync("/health", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task BuiltInBehaviors_AreRegistered_BeforeTheHostServes()
    {
        await using var platform = PlatformTestHost.Start();

        var behaviors = await platform.Admin.ListBehaviors();

        var echo = Assert.Single(behaviors.Behaviors, behavior => behavior.Key == "echo");
        Assert.Equal("built-in", echo.Source);
        Assert.Empty(behaviors.Packages);
    }

    [Fact]
    public async Task StoredExtensions_AreRestored_BeforeTheHostServes()
    {
        using var pluginsDirectory = TemporaryDirectory.Create();
        await pluginsDirectory.Write(SamplePlugin.FileName, SamplePlugin.Bytes, TestContext.Current.CancellationToken);

        await using var platform = PlatformTestHost.Start(
            new PlatformTestSettings { PluginsDirectory = pluginsDirectory.Path });

        var behaviors = await platform.Admin.ListBehaviors();

        // Assignable on the very first request, with no upload in this process — the package was picked
        // up from durable storage during startup.
        var reverse = Assert.Single(behaviors.Behaviors, behavior => behavior.Key == SamplePlugin.BehaviorKey);
        Assert.Equal($"extension:{SamplePlugin.FileName}", reverse.Source);
        var package = Assert.Single(behaviors.Packages);
        Assert.True(package.Loaded);
        Assert.Equal([SamplePlugin.BehaviorKey], package.BehaviorKeys);
        Assert.Null(package.Error);
    }

    [Fact]
    public async Task AStoredPackageThatWillNotLoad_IsReported_AndTheRestOfThePlatformStillServes()
    {
        using var pluginsDirectory = TemporaryDirectory.Create();
        await pluginsDirectory.Write("Broken.dll", SamplePlugin.Corrupt, TestContext.Current.CancellationToken);
        await pluginsDirectory.Write(SamplePlugin.FileName, SamplePlugin.Bytes, TestContext.Current.CancellationToken);

        await using var platform = PlatformTestHost.Start(
            new PlatformTestSettings { PluginsDirectory = pluginsDirectory.Path });

        var behaviors = await platform.Admin.ListBehaviors();

        // One bad package is contained: named, explained and addressable for repair, while the good
        // package next to it loaded and the host came up.
        var broken = Assert.Single(behaviors.Packages, package => package.PackageName == "Broken.dll");
        Assert.False(broken.Loaded);
        Assert.Empty(broken.BehaviorKeys);
        Assert.NotNull(broken.Error);
        Assert.Contains(behaviors.Packages, package => package is { PackageName: SamplePlugin.FileName, Loaded: true });
        Assert.Contains(behaviors.Behaviors, behavior => behavior.Key == SamplePlugin.BehaviorKey);
        Assert.Contains(behaviors.Behaviors, behavior => behavior.Key == "echo");
    }

    [Fact]
    public void AnUnreachableExtensionStore_AbortsStartup_RatherThanServingAnIncompleteCatalog()
    {
        var store = new ControllableExtensionStore { IsReachable = false };

        var start = () => PlatformTestHost.Start(new PlatformTestSettings { ExtensionStore = store }).Dispose();

        // Fail closed: the process never binds a port, so a rollout gated on health rolls back instead of
        // going green with behaviors silently missing.
        var failure = Assert.Throws<InvalidOperationException>(start);
        Assert.Contains("Refusing to serve", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AReachableButEmptyStore_IsANormalStart()
    {
        var store = new ControllableExtensionStore();

        await using var platform = PlatformTestHost.Start(new PlatformTestSettings { ExtensionStore = store });

        var behaviors = await platform.Admin.ListBehaviors();

        Assert.Empty(behaviors.Packages);
        Assert.Contains(behaviors.Behaviors, behavior => behavior.Key == "echo");
    }

    // Offline parity. The model subsystem is optional in a way the extension store deliberately is not: a
    // behavior catalog must be complete to route correctly, whereas an absent model degrades exactly one bot
    // per assignment. These three are what makes a contributor's machine, and CI, need no credential at all.

    [Fact]
    public async Task TheHostStarts_WithNoModelConfigurationSectionAtAll_AndEveryOtherBotWorks()
    {
        await using var platform = PlatformTestHost.Start(new PlatformTestSettings { ConfigureModelSection = false });

        var bot = await platform.RegisterBot("Echo", "echo", "111:no-model-section-token");

        // No Model section, no credential, no provider — and a non-LLM bot is completely unaffected. Every
        // option has a working default and none of them is a secret, so there is nothing here to configure
        // before the platform is useful.
        Assert.Equal(
            ["echo: hello"], await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ABotWithNoCredentialAnywhere_IsToldItIsNotConfigured_AndShowsAsFailing()
    {
        await using var platform = PlatformTestHost.Start(new PlatformTestSettings { ConfigureModelSection = false });
        var behavior = platform.RegisterBehavior(new ModelCallingBehavior());
        var bot = await platform.RegisterBot("Model bot", ModelCallingBehavior.DefaultKey, "222:keyless-token");
        await platform.ConfigureModel(bot.Id, new BotModelSettings("gpt-4o-mini"));

        for (var update = 0; update < BotHealthTracker.FailureThreshold; update++)
        {
            await bot.DeliverAndAwaitReply($"update {update}", TestContext.Current.CancellationToken);
        }

        // Actionable rather than mysterious: the bot says what is missing, and the bots list shows an
        // operator which bot is affected without them having to read a log.
        Assert.All(behavior.Failures, failure => Assert.IsType<NotConfiguredError>(failure));
        await Wait.Until(
            async () => (await bot.Current()).Status == nameof(BotStatus.Failing),
            () => $"bot {bot.Id} to be reported Failing",
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TheProviderIsNeverContactedAtStartup_EvenWithAnUnreachableEndpointConfigured()
    {
        await using var platform = PlatformTestHost.Start(new PlatformTestSettings
        {
            ModelBaseAddress = "https://model-provider.invalid/v1"
        });
        await platform.SetPlatformCredential("sk-never-verified");

        var behaviors = await platform.Admin.ListBehaviors();

        // Not to verify the credential, not to enumerate models, not to health-check. Startup that reached
        // the provider would make every deployment depend on it being up, and would make configuring the
        // platform impossible in exactly the situation an operator most needs to.
        Assert.Empty(platform.Models.Calls);
        Assert.Contains(behaviors.Behaviors, behavior => behavior.Key == "echo");
    }
}