namespace TelegramBotPlatform.Application;

/// <summary>
/// Resolves the bot behind a <see cref="BotUpdate"/> and dispatches to its assigned <see cref="IBotBehavior"/>.
/// A fault in one bot's update — a bad behavior, a downstream error — is contained here and never stops
/// another bot's updates from being processed.
/// </summary>
public sealed class BotUpdateRouter(
    IBotRegistry botRegistry,
    IBehaviorCatalog behaviorCatalog,
    IBotClientRegistry botClientRegistry,
    IServiceProvider serviceProvider,
    BotHealthTracker healthTracker,
    ModelHealthSignal modelHealth,
    DataHealthSignal dataHealth,
    IBotLifecycle botLifecycle,
    ILogger<BotUpdateRouter> logger) : IConsumer<BotUpdate>
{
    public Task Consume(ConsumeContext<BotUpdate> context) =>
        Route(context.Message.BotId, context.Message.Update, context.CancellationToken);

    /// <summary>The routing logic itself, factored out of <see cref="Consume"/> so it is testable without a MassTransit consume context.</summary>
    public async Task Route(long botId, Update update, CancellationToken cancellationToken)
    {
        // Tags the current trace with the owning bot so per-bot latency/failures stay measurable as the
        // fleet grows.
        System.Diagnostics.Activity.Current?.SetTag("bot.id", botId);

        var registration = await botRegistry.Get(botId, cancellationToken);
        if (registration is null)
        {
            logger.LogWarning("Received an update for unknown bot {BotId}; dropping it.", botId);
            return;
        }

        if (!behaviorCatalog.TryGet(registration.BehaviorKey, out var behavior) || behavior is null)
        {
            logger.LogError(
                "Bot {BotId} is assigned unknown behavior {BehaviorKey}; dropping its update.",
                botId, registration.BehaviorKey);
            return;
        }

        // Resolve the bot's client here rather than injecting it, so a bot with no live client (e.g. removed
        // while an update was in flight) is dropped on this path instead of throwing during consumer
        // construction — which would bypass this whole containment method and fault the message.
        if (!botClientRegistry.TryGet(botId, out var client) || client is null)
        {
            logger.LogWarning("No Telegram client is registered for bot {BotId}; dropping its update.", botId);
            return;
        }

        var updateContext = new BotUpdateContext(botId, update, client, serviceProvider);

        // Linked with the bot's own token, so disabling or removing a bot abandons whatever it is mid-way
        // through — the consume token alone only covers the host shutting down.
        using var updateCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, botLifecycle.TokenFor(botId));

        try
        {
            await behavior.HandleUpdate(updateContext, updateCancellation.Token);
            await RecordHealth(botId, cancellationToken);
        }
        catch (OperationCanceledException) when (updateCancellation.IsCancellationRequested)
        {
            // The bot was taken down, or the host is shutting down, while this update was in flight. It is
            // abandoned on purpose: no reply, and no health verdict either way — there is nobody left to
            // report to, and the bot is not the thing that failed.
            logger.LogInformation("Update for bot {BotId} was abandoned; the bot stopped serving.", botId);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Contain the fault to this bot/update — never let it propagate and stall other bots.
            logger.LogError(exception, "Behavior {BehaviorKey} failed handling an update for bot {BotId}.", registration.BehaviorKey, botId);
            await healthTracker.RecordFailure(botId, cancellationToken);
        }
    }

    /// <summary>
    /// The verdict on an update whose behavior returned normally — which, because both the model and the
    /// storage seams report failures as a <c>Result</c>, is what a bot in the middle of a total outage does on
    /// every single update. Left as an unconditional <c>RecordSuccess</c>, that bot would clear its own
    /// durable <c>Failing</c> flag forever and look healthy throughout.
    /// <para>
    /// The middle state is not an edge case: a bot whose only traffic is its own rate limit refusing it, or
    /// its own footprint limit refusing a write, has neither failed nor served — so it must neither become
    /// <c>Failing</c> nor clear an existing one.
    /// </para>
    /// <para>
    /// The two seams are combined rather than checked in turn: <b>any</b> counted failure marks the bot, and
    /// the not-counted state only survives when nothing anywhere in the update actually worked. A bot that
    /// answered from its model and was then refused an oversized query did serve.
    /// </para>
    /// </summary>
    private async Task RecordHealth(long botId, CancellationToken cancellationToken)
    {
        if (modelHealth.Outcome == ModelHealthOutcome.CountedFailure
            || dataHealth.Outcome == DataHealthOutcome.CountedFailure)
        {
            await healthTracker.RecordFailure(botId, cancellationToken);

            return;
        }

        var refusedOnly =
            (modelHealth.Outcome == ModelHealthOutcome.NotCounted || dataHealth.Outcome == DataHealthOutcome.NotCounted)
            && !modelHealth.Succeeded
            && !dataHealth.Succeeded;

        if (refusedOnly)
        {
            return;
        }

        await healthTracker.RecordSuccess(botId, cancellationToken);
    }

    private sealed class BotUpdateContext(long botId, Update update, ITelegramBotClient client, IServiceProvider services)
        : IBotUpdateContext
    {
        public long BotId { get; } = botId;
        public Update Update { get; } = update;
        public ITelegramBotClient Client { get; } = client;
        public IServiceProvider Services { get; } = services;

        // Resolved from the update's own scope, and on demand rather than up front: the seam binds to the
        // bot this update arrived for, and a behavior that never asks for a model must not pay for one being
        // built.
        public IModelCompletion Model => Services.GetRequiredService<IModelCompletion>();

        // Same reasoning, and it matters more here: resolving this eagerly would locate a store for every
        // update of every bot, including the ones whose behavior ships no scripts and has none.
        public IBotData Data => Services.GetRequiredService<IBotData>();
    }
}