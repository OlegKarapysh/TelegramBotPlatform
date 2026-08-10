using FluentResults;
using TelegramBotPlatform.Application;
using TelegramBotPlatform.Application.Models;
using TelegramBotPlatform.Public.Behaviors;
using TelegramBotPlatform.Public.Bots;
using TelegramBotPlatform.Public.Models;

namespace TelegramBotPlatform.UnitTests;

/// <summary>
/// The structural rules a configuration must satisfy, the one normalisation applied on the way in, and the
/// refusal that keeps a model-requiring behavior from being left without a model.
/// </summary>
public sealed class ModelConfigurationServiceTests
{
    private const long BotId = 7;

    [Fact]
    public async Task Set_StoresTheConfiguration()
    {
        var service = CreateService(out var store);

        var result = await service.Set(
            BotId, new BotModelSettings("gpt-4o-mini", Temperature: 0.5f), TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal("gpt-4o-mini", store.Stored[BotId].Model);
        Assert.Equal(0.5f, store.Stored[BotId].Temperature);
    }

    [Fact]
    public async Task Set_Fails_ForABotThatDoesNotExist()
    {
        var service = CreateService(out var store);

        var result = await service.Set(999, new BotModelSettings("gpt-4o-mini"), TestContext.Current.CancellationToken);

        Assert.True(result.IsFailed);
        Assert.Empty(store.Stored);
    }

    [Theory]
    [MemberData(nameof(StructurallyInvalid))]
    public async Task Set_Refuses_StructurallyInvalidSettings(BotModelSettings settings, string expectedField)
    {
        var service = CreateService(out var store);

        var result = await service.Set(BotId, settings, TestContext.Current.CancellationToken);

        Assert.True(result.IsFailed);
        Assert.Contains(expectedField, result.Errors.Single().Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(store.Stored);
    }

    [Fact]
    public async Task Set_Accepts_AModelItCannotVerify()
    {
        // Whether the model exists is a provider fact, and checking it would make configuring the platform
        // depend on the provider being up. It surfaces at the first request instead, naming the model.
        var service = CreateService(out var store);

        var result = await service.Set(
            BotId, new BotModelSettings("no-such-model-anywhere"), TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal("no-such-model-anywhere", store.Stored[BotId].Model);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\n ")]
    public async Task Set_NormalisesAWhitespaceOnlyPrompt_ToNone(string prompt)
    {
        // "Cleared" and "never set" have to be one state, or prompt resolution stops being a single ?? —
        // an operator clearing their prompt with a space would leave the behavior's discarded and the bot
        // instructed with whitespace.
        var service = CreateService(out var store);

        await service.Set(
            BotId, new BotModelSettings("gpt-4o-mini", SystemPrompt: prompt), TestContext.Current.CancellationToken);

        Assert.Null(store.Stored[BotId].SystemPrompt);
    }

    [Fact]
    public async Task Set_KeepsAPromptThatOnlyLooksBlank_WhenItHasContent()
    {
        var service = CreateService(out var store);

        await service.Set(
            BotId,
            new BotModelSettings("gpt-4o-mini", SystemPrompt: "  Be terse.  "),
            TestContext.Current.CancellationToken);

        // Trimmed nowhere: leading and trailing space in a prompt is the operator's to have.
        Assert.Equal("  Be terse.  ", store.Stored[BotId].SystemPrompt);
    }

    [Fact]
    public async Task Get_ReportsNotFound_WhenTheBotHasNoConfiguration()
    {
        var service = CreateService(out _);

        var result = await service.Get(BotId, TestContext.Current.CancellationToken);

        Assert.IsType<ModelConfigurationNotFoundError>(result.Errors.Single());
    }

    [Fact]
    public async Task Remove_TakesTheConfigurationAway()
    {
        var service = CreateService(out var store);
        await service.Set(BotId, new BotModelSettings("gpt-4o-mini"), TestContext.Current.CancellationToken);

        var result = await service.Remove(BotId, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Empty(store.Stored);
    }

    [Fact]
    public async Task Remove_IsRefused_WhenTheBotsBehaviorRequiresAModel()
    {
        // Allowing it would leave the bot running and answering every update with "not configured" — which
        // looks healthy to the operator right up until a user complains.
        var service = CreateService(out var store, behaviorRequiresModel: true);
        await service.Set(BotId, new BotModelSettings("gpt-4o-mini"), TestContext.Current.CancellationToken);

        var result = await service.Remove(BotId, TestContext.Current.CancellationToken);

        var inUse = Assert.IsType<ModelConfigurationInUseError>(result.Errors.Single());
        Assert.Equal([BotId], inUse.BotIds);
        Assert.Single(store.Stored);
    }

    [Fact]
    public async Task Remove_ReportsNotFound_WhenThereWasNoConfiguration()
    {
        var service = CreateService(out _);

        var result = await service.Remove(BotId, TestContext.Current.CancellationToken);

        Assert.IsType<ModelConfigurationNotFoundError>(result.Errors.Single());
    }

    [Fact]
    public void RequiresConfiguration_ReportsWhatTheBehaviorDeclares()
    {
        var requiring = CreateService(out _, behaviorRequiresModel: true);
        var optional = CreateService(out _);

        var (declared, notDeclared) = (requiring.RequiresConfiguration("test"), optional.RequiresConfiguration("test"));

        Assert.True(declared);
        Assert.False(notDeclared);
    }

    public static TheoryData<BotModelSettings, string> StructurallyInvalid() => new()
    {
        { new BotModelSettings(""), "model" },
        { new BotModelSettings("   "), "model" },
        { new BotModelSettings(new string('m', 129)), "model" },
        { new BotModelSettings("m", Temperature: -0.1f), "temperature" },
        { new BotModelSettings("m", Temperature: 2.1f), "temperature" },
        { new BotModelSettings("m", TopP: 0f), "topP" },
        { new BotModelSettings("m", TopP: 1.1f), "topP" },
        { new BotModelSettings("m", RequestsPerMinute: 0), "requestsPerMinute" },
        { new BotModelSettings("m", ContextCharacterLimit: 0), "contextCharacterLimit" },
        { new BotModelSettings("m", AnswerCharacterLimit: 0), "answerCharacterLimit" },
        { new BotModelSettings("m", AttemptTimeout: TimeSpan.Zero), "attemptTimeout" },
        { new BotModelSettings("m", TotalBudget: TimeSpan.Zero), "totalBudget" },
        { new BotModelSettings("m", MaxRetries: -1), "maxRetries" },
        { new BotModelSettings("m", MaxRetries: 11), "maxRetries" },
        // The contradiction the spec settled by splitting per-attempt from total: a budget shorter than one
        // attempt makes the retry count unreachable.
        {
            new BotModelSettings("m", AttemptTimeout: TimeSpan.FromSeconds(60), TotalBudget: TimeSpan.FromSeconds(30)),
            "totalBudget"
        }
    };

    private static ModelConfigurationService CreateService(
        out FakeConfigurationStore store, bool behaviorRequiresModel = false)
    {
        store = new FakeConfigurationStore();
        var registry = new FakeBotRegistry();
        registry.Seed(BotId);
        var catalog = new BehaviorCatalog();
        catalog.Register(new FakeBehavior("test", behaviorRequiresModel), "test");

        return new ModelConfigurationService(store, registry, catalog);
    }

    private sealed class FakeConfigurationStore : IModelConfigurationStore
    {
        public Dictionary<long, BotModelSettings> Stored { get; } = new();

        public Task<BotModelConfiguration?> Get(long botId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Stored.TryGetValue(botId, out var settings)
                ? new BotModelConfiguration(botId, settings, DateTime.UtcNow, DateTime.UtcNow)
                : null);

        public Task<BotModelConfiguration> Set(
            long botId, BotModelSettings settings, CancellationToken cancellationToken = default)
        {
            Stored[botId] = settings;

            return Task.FromResult(new BotModelConfiguration(botId, settings, DateTime.UtcNow, DateTime.UtcNow));
        }

        public Task<bool> Remove(long botId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Stored.Remove(botId));
    }

    private sealed class FakeBehavior(string key, bool requiresModelConfiguration) : IBotBehavior
    {
        public string Key { get; } = key;
        public string DisplayName => $"Fake:{Key}";
        public string ContractVersion => BehaviorContractVersion.Current;
        public bool RequiresModelConfiguration { get; } = requiresModelConfiguration;

        public Task HandleUpdate(IBotUpdateContext context, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class FakeBotRegistry : IBotRegistry
    {
        private readonly HashSet<long> _bots = [];

        public void Seed(long botId) => _bots.Add(botId);

        public Task<BotRegistration?> Get(long botId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_bots.Contains(botId)
                ? new BotRegistration(botId, botId, null, $"Bot {botId}", "test", BotStatus.Active, DateTime.UtcNow, DateTime.UtcNow)
                : null);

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