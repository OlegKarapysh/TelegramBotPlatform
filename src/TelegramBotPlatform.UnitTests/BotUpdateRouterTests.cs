using FluentResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Telegram.Bot;
using Telegram.Bot.Types;
using TelegramBotPlatform.Application;
using TelegramBotPlatform.Application.Data;
using TelegramBotPlatform.Application.Models;
using TelegramBotPlatform.Public;
using TelegramBotPlatform.Public.Behaviors;
using TelegramBotPlatform.Public.Bots;
using TelegramBotPlatform.Public.Models;

namespace TelegramBotPlatform.UnitTests;

public sealed class BotUpdateRouterTests
{
    private static readonly Update _sampleUpdate = new();

    [Fact]
    public async Task Route_DispatchesToTheBotsAssignedBehavior()
    {
        var registry = new FakeBotRegistry();
        registry.Seed(Registration(1, "recording"));
        var catalog = new BehaviorCatalog();
        var behavior = new RecordingBehavior();
        catalog.Register(behavior, "built-in");
        var router = CreateRouter(registry, catalog);

        await router.Route(botId: 1, _sampleUpdate, TestContext.Current.CancellationToken);

        Assert.Equal(1, behavior.CallCount);
        Assert.Equal(1, behavior.LastContext!.BotId);
        Assert.Same(_sampleUpdate, behavior.LastContext.Update);
    }

    [Fact]
    public async Task Route_DoesNothing_WhenBotIsUnknown()
    {
        var registry = new FakeBotRegistry();
        var catalog = new BehaviorCatalog();
        var behavior = new RecordingBehavior();
        catalog.Register(behavior, "built-in");
        var router = CreateRouter(registry, catalog);

        await router.Route(botId: 999, _sampleUpdate, TestContext.Current.CancellationToken);

        Assert.Equal(0, behavior.CallCount);
    }

    [Fact]
    public async Task Route_DoesNothing_WhenBehaviorKeyIsUnknown()
    {
        var registry = new FakeBotRegistry();
        registry.Seed(Registration(1, "missing-behavior"));
        var catalog = new BehaviorCatalog();
        var router = CreateRouter(registry, catalog);

        var exception = await Record.ExceptionAsync(() => router.Route(botId: 1, _sampleUpdate, TestContext.Current.CancellationToken));

        Assert.Null(exception);
    }

    [Fact]
    public async Task Route_ContainsAFaultInOneBotsBehavior_WithoutThrowing()
    {
        var registry = new FakeBotRegistry();
        registry.Seed(Registration(1, "throwing"));
        var catalog = new BehaviorCatalog();
        catalog.Register(new ThrowingBehavior(), "built-in");
        var router = CreateRouter(registry, catalog);

        var exception = await Record.ExceptionAsync(() => router.Route(botId: 1, _sampleUpdate, TestContext.Current.CancellationToken));

        Assert.Null(exception);
    }

    [Fact]
    public async Task Route_DropsTheUpdate_WhenTheBotHasNoLiveClient()
    {
        var registry = new FakeBotRegistry();
        registry.Seed(Registration(1, "recording"));
        var catalog = new BehaviorCatalog();
        var behavior = new RecordingBehavior();
        catalog.Register(behavior, "built-in");
        var clientRegistry = new FakeBotClientRegistry { HasClient = false };
        var router = CreateRouter(registry, catalog, clientRegistry: clientRegistry);

        var exception = await Record.ExceptionAsync(() => router.Route(botId: 1, _sampleUpdate, TestContext.Current.CancellationToken));

        Assert.Null(exception);
        Assert.Equal(0, behavior.CallCount);
    }

    // The three-state health decision. The seam reports model failures as a Result, so every behavior below
    // returns NORMALLY — which is exactly why an unconditional RecordSuccess on that path would be wrong.

    [Fact]
    public async Task Route_MarksTheBotFailing_WhenTheModelFailedInAWayThatCounts()
    {
        var registry = new FakeBotRegistry();
        registry.Seed(Registration(1, "signalling"));
        var signal = new ModelHealthSignal();
        var catalog = new BehaviorCatalog();
        catalog.Register(
            new SignallingBehavior(signal, health => health.RecordFailure(new TemporarilyUnavailableError("down"))),
            "built-in");
        var router = CreateRouter(registry, catalog, signal);

        for (var update = 0; update < BotHealthTracker.FailureThreshold; update++)
        {
            await router.Route(botId: 1, _sampleUpdate, TestContext.Current.CancellationToken);
        }

        Assert.Equal([BotStatus.Failing], registry.StatusWrites);
    }

    [Fact]
    public async Task Route_NeitherFlagsNorClears_WhenTheOnlyFailureWasOneThePlatformChose()
    {
        var registry = new FakeBotRegistry();
        registry.Seed(Registration(1, "signalling", BotStatus.Failing));
        var signal = new ModelHealthSignal();
        var catalog = new BehaviorCatalog();
        catalog.Register(
            new SignallingBehavior(
                signal, health => health.RecordFailure(new RateLimitedError("held back", RateLimitCeiling.Bot))),
            "built-in");
        var router = CreateRouter(registry, catalog, signal);

        await router.Route(botId: 1, _sampleUpdate, TestContext.Current.CancellationToken);

        // A bot obeying its own limit has neither served nor failed, so nothing was learned about it — and a
        // flag an operator is already looking at must not be cleared by an update that never tried.
        Assert.Empty(registry.StatusWrites);
    }

    [Fact]
    public async Task Route_ClearsFailing_WhenTheModelAnswered()
    {
        var registry = new FakeBotRegistry();
        registry.Seed(Registration(1, "signalling", BotStatus.Failing));
        var signal = new ModelHealthSignal();
        var catalog = new BehaviorCatalog();
        catalog.Register(new SignallingBehavior(signal, health => health.RecordSuccess()), "built-in");
        var router = CreateRouter(registry, catalog, signal);

        await router.Route(botId: 1, _sampleUpdate, TestContext.Current.CancellationToken);

        Assert.Equal([BotStatus.Active], registry.StatusWrites);
    }

    [Fact]
    public async Task Route_ClearsFailing_WhenTheBehaviorNeverReachedForAModel()
    {
        var registry = new FakeBotRegistry();
        registry.Seed(Registration(1, "recording", BotStatus.Failing));
        var catalog = new BehaviorCatalog();
        catalog.Register(new RecordingBehavior(), "built-in");
        var router = CreateRouter(registry, catalog);

        await router.Route(botId: 1, _sampleUpdate, TestContext.Current.CancellationToken);

        // The health signal must not change what a bot with no model at all does — an ordinary behavior
        // handling an ordinary update still recovers by handling it.
        Assert.Equal([BotStatus.Active], registry.StatusWrites);
    }

    [Fact]
    public async Task Route_AbandonsTheUpdate_WhenTheBotStopsServing()
    {
        var registry = new FakeBotRegistry();
        registry.Seed(Registration(1, "cancellable", BotStatus.Failing));
        var catalog = new BehaviorCatalog();
        var behavior = new CancellationObservingBehavior();
        catalog.Register(behavior, "built-in");
        var router = CreateRouter(registry, catalog, lifecycle: FakeBotLifecycle.AlreadyStopped);

        var exception = await Record.ExceptionAsync(
            () => router.Route(botId: 1, _sampleUpdate, TestContext.Current.CancellationToken));

        // Abandoned, not failed: the update is contained here, and the bot the operator just took down is
        // neither flagged for it nor credited with a success it never delivered.
        Assert.Null(exception);
        Assert.True(behavior.SawCancellation);
        Assert.Empty(registry.StatusWrites);
    }

    private static BotUpdateRouter CreateRouter(
        IBotRegistry registry,
        IBehaviorCatalog catalog,
        ModelHealthSignal? modelHealth = null,
        IBotLifecycle? lifecycle = null,
        IBotClientRegistry? clientRegistry = null,
        DataHealthSignal? dataHealth = null) =>
        new(registry,
            catalog,
            clientRegistry ?? new FakeBotClientRegistry(),
            new ServiceCollection().BuildServiceProvider(),
            new BotHealthTracker(registry, new BotFailureCounter(), NullLogger<BotHealthTracker>.Instance),
            modelHealth ?? new ModelHealthSignal(),
            dataHealth ?? new DataHealthSignal(),
            lifecycle ?? new FakeBotLifecycle(),
            NullLogger<BotUpdateRouter>.Instance);

    private static BotRegistration Registration(long id, string behaviorKey, BotStatus status = BotStatus.Active) =>
        new(id, TelegramBotId: 1000 + id, Username: "bot", Label: "Bot", behaviorKey, status, DateTime.UtcNow, DateTime.UtcNow);

    private sealed class FakeBotRegistry : IBotRegistry
    {
        private readonly Dictionary<long, BotRegistration> _bots = new();

        /// <summary>Every status the router's health decision actually wrote — including, crucially, none.</summary>
        public List<BotStatus> StatusWrites { get; } = [];

        public void Seed(BotRegistration registration) => _bots[registration.Id] = registration;

        public Task<Result<BotRegistration>> Add(long telegramBotId, string? username, string label, string behaviorKey, byte[] encryptedToken, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<BotRegistration?> Get(long botId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_bots.GetValueOrDefault(botId));

        public Task<byte[]?> GetEncryptedToken(long botId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<BotRegistration>> List(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> UpdateStatus(long botId, BotStatus status, CancellationToken cancellationToken = default)
        {
            StatusWrites.Add(status);
            // Applied, not merely recorded: the tracker skips a write when the bot already reads that way, so
            // a fake that forgot would turn one flag into one per update.
            _bots[botId] = _bots[botId] with { Status = status };

            return Task.FromResult(Result.Ok());
        }

        public Task<Result> UpdateToken(long botId, long telegramBotId, byte[] encryptedToken, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> Remove(long botId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// A lifecycle that runs no bots. <see cref="AlreadyStopped"/> is the one an update meets when the
    /// operator disabled or removed its bot while it was in flight.
    /// </summary>
    private sealed class FakeBotLifecycle : IBotLifecycle
    {
        public static FakeBotLifecycle AlreadyStopped => new() { Token = new CancellationToken(canceled: true) };

        public CancellationToken Token { get; init; } = CancellationToken.None;

        public Task Start(long botId, string token, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Stop(long botId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Remove(long botId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public CancellationToken TokenFor(long botId) => Token;
    }

    private sealed class FakeBotClientRegistry : IBotClientRegistry
    {
        private readonly ITelegramBotClient _client = new TelegramBotClient("123456:fake-token-never-called");

        public bool HasClient { get; init; } = true;

        public ITelegramBotClient Get(long botId) =>
            HasClient ? _client : throw new InvalidOperationException($"No client for bot {botId}.");

        public bool TryGet(long botId, out ITelegramBotClient? client)
        {
            client = HasClient ? _client : null;
            return HasClient;
        }

        public void Set(long botId, string token) { }

        public void Remove(long botId) { }
    }

    private sealed class RecordingBehavior : IBotBehavior
    {
        public int CallCount { get; private set; }
        public IBotUpdateContext? LastContext { get; private set; }

        public string Key => "recording";
        public string DisplayName => "Recording";
        public string ContractVersion => BehaviorContractVersion.Current;

        public Task HandleUpdate(IBotUpdateContext context, CancellationToken cancellationToken)
        {
            CallCount++;
            LastContext = context;
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingBehavior : IBotBehavior
    {
        public string Key => "throwing";
        public string DisplayName => "Throwing";
        public string ContractVersion => BehaviorContractVersion.Current;

        public Task HandleUpdate(IBotUpdateContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("boom");
    }

    /// <summary>
    /// A behavior that leaves a model verdict behind and then <b>returns normally</b>, which is what the real
    /// seam's Result-based failures produce and the whole reason the router cannot read success from a
    /// behavior returning without throwing. It writes the signal the completion service would have written.
    /// </summary>
    private sealed class SignallingBehavior(ModelHealthSignal signal, Action<ModelHealthSignal> record) : IBotBehavior
    {
        public string Key => "signalling";
        public string DisplayName => "Signalling";
        public string ContractVersion => BehaviorContractVersion.Current;

        public Task HandleUpdate(IBotUpdateContext context, CancellationToken cancellationToken)
        {
            record(signal);

            return Task.CompletedTask;
        }
    }

    private sealed class CancellationObservingBehavior : IBotBehavior
    {
        public bool SawCancellation { get; private set; }

        public string Key => "cancellable";
        public string DisplayName => "Cancellable";
        public string ContractVersion => BehaviorContractVersion.Current;

        public Task HandleUpdate(IBotUpdateContext context, CancellationToken cancellationToken)
        {
            SawCancellation = cancellationToken.IsCancellationRequested;
            cancellationToken.ThrowIfCancellationRequested();

            return Task.CompletedTask;
        }
    }
}