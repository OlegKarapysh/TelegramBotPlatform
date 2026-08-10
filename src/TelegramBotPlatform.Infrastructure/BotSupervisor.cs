namespace TelegramBotPlatform.Infrastructure;

/// <summary>
/// Starts and stops the per-bot receiver (long-polling in Development, a webhook otherwise) that feeds
/// <see cref="BotUpdate"/>s onto the bus. Registering/removing/disabling one bot only ever touches that
/// bot's entry here — every other running bot is untouched.
/// </summary>
public sealed class BotSupervisor(
    PollingBotReceiver pollingReceiver,
    WebhookSecretProvider webhookSecretProvider,
    IBotClientRegistry botClientRegistry,
    IHostEnvironment environment,
    IOptions<PlatformOptions> platformOptions,
    ILogger<BotSupervisor> logger) : IBotLifecycle
{
    private readonly ConcurrentDictionary<long, RunningBot> _runningBots = new();

    /// <summary>Starts (or restarts, e.g. after a token rotation) the receiver for <paramref name="botId"/>.</summary>
    public async Task Start(long botId, string token, CancellationToken cancellationToken)
    {
        botClientRegistry.Set(botId, token);
        var client = botClientRegistry.Get(botId);

        StopReceiveLoop(botId);

        // Every running bot gets one, in both modes. In Development it also stops the polling loop; in
        // either mode it is what TokenFor hands to an update in flight, so taking a bot down abandons the
        // work it was mid-way through instead of letting it answer from a bot that has stopped.
        var cts = new CancellationTokenSource();

        if (environment.IsDevelopment())
        {
            var loopToken = cts.Token;
            var receiveLoop = Task.Run(() => RunPollingLoop(botId, client, loopToken), CancellationToken.None);
            _runningBots[botId] = new RunningBot(cts, receiveLoop, IsWebhook: false);
        }
        else
        {
            var baseUrl = platformOptions.Value.WebhookBaseUrl
                ?? throw new InvalidOperationException("Platform:WebhookBaseUrl is required outside Development.");
            var secret = webhookSecretProvider.GetSecret(botId);

            await client.SetWebhook(
                url: $"{baseUrl.TrimEnd('/')}/{botId}",
                secretToken: secret,
                cancellationToken: cancellationToken);

            _runningBots[botId] = new RunningBot(cts, ReceiveLoop: null, IsWebhook: true);
        }

        logger.LogInformation("Bot {BotId} started ({Mode})", botId, environment.IsDevelopment() ? "polling" : "webhook");
    }

    /// <summary>Stops serving <paramref name="botId"/> without forgetting its client (used by disable).</summary>
    public async Task Stop(long botId, CancellationToken cancellationToken)
    {
        if (_runningBots.TryGetValue(botId, out var running) && running.IsWebhook
            && botClientRegistry.TryGet(botId, out var client) && client is not null)
        {
            try
            {
                await client.DeleteWebhook(cancellationToken: cancellationToken);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Failed to delete webhook for bot {BotId}.", botId);
            }
        }

        StopReceiveLoop(botId);
        logger.LogInformation("Bot {BotId} stopped", botId);
    }

    /// <summary>Stops the bot and forgets its client entirely (used by remove).</summary>
    public async Task Remove(long botId, CancellationToken cancellationToken)
    {
        await Stop(botId, cancellationToken);
        botClientRegistry.Remove(botId);
    }

    private async Task RunPollingLoop(long botId, ITelegramBotClient client, CancellationToken cancellationToken)
    {
        try
        {
            await client.DeleteWebhook(cancellationToken: cancellationToken);
            await pollingReceiver.RunAsync(botId, client, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Expected on stop/rotate/disable/remove.
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Polling loop for bot {BotId} terminated unexpectedly.", botId);
        }
    }

    /// <summary>
    /// This bot's cancellation token, or <see cref="CancellationToken.None"/> when it is not running here.
    /// <para>
    /// Read from the dictionary rather than cached anywhere: <see cref="Start"/> replaces the entry on a
    /// restart or a token rotation, and an update must link the token of the receiver it actually arrived
    /// through.
    /// </para>
    /// </summary>
    public CancellationToken TokenFor(long botId) =>
        _runningBots.TryGetValue(botId, out var running) ? running.Cts.Token : CancellationToken.None;

    private void StopReceiveLoop(long botId)
    {
        if (_runningBots.TryRemove(botId, out var running))
        {
            // Cancelled but deliberately not disposed. The token is handed out to in-flight updates by
            // TokenFor, which link it into their own sources; disposing here would race that linking for
            // the exact updates this cancellation exists to abandon. One finalizer-free object per bot
            // start, held only until the last handler holding its token lets go.
            running.Cts.Cancel();
        }
    }

    private sealed record RunningBot(CancellationTokenSource Cts, Task? ReceiveLoop, bool IsWebhook);
}