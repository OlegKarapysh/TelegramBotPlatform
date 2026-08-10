namespace TelegramBotPlatform.Public;

/// <summary>
/// Starts/stops a bot's receiver (long-polling or webhook). Implemented by the Infrastructure-level
/// <c>BotSupervisor</c>; depended on from Application (<c>BotRegistrationService</c>) through this
/// abstraction so Application never references Infrastructure directly.
/// </summary>
public interface IBotLifecycle
{
    Task Start(long botId, string token, CancellationToken cancellationToken = default);
    Task Stop(long botId, CancellationToken cancellationToken = default);
    Task Remove(long botId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The token that is cancelled when this bot stops serving — disabled, removed, or its receiver rotated.
    /// Linked with the consume token before a behavior is invoked, so an update in flight when the operator
    /// takes the bot down is abandoned rather than answered by a bot that is no longer running.
    /// <para>
    /// A bot this lifecycle is not running has nothing to cancel, and answers
    /// <see cref="CancellationToken.None"/>: its updates are dropped earlier, when no client resolves for it.
    /// </para>
    /// </summary>
    CancellationToken TokenFor(long botId);
}