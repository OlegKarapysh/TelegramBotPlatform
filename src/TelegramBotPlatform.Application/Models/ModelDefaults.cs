namespace TelegramBotPlatform.Application.Models;

/// <summary>
/// The platform-wide numbers this layer needs: the fallbacks a bot's own configuration overrides, plus the
/// one ceiling no bot can override.
/// <para>
/// It exists as a value rather than as an options type because <c>ModelOptions</c> lives in Infrastructure and
/// this layer must not reference it — the same reason <c>BehaviorExtensionService</c> is handed its size
/// ceiling as a number. The composition root reads the options once and registers this.
/// </para>
/// <para>
/// Every value but the first is a <b>fallback, not a cap</b>: a bot's row overrides it, and moving one moves
/// every bot that never overrode it. Nothing copies these into a bot's row, so a default that changes takes
/// effect immediately for everyone still on it.
/// </para>
/// </summary>
/// <param name="PlatformRequestsPerMinute">
/// The one that is a cap. It applies to every request regardless of which credential it draws on, so a bot on
/// its own key is under it too.
/// </param>
public sealed record ModelDefaults(
    int PlatformRequestsPerMinute,
    int RequestsPerMinute,
    int ContextCharacterLimit,
    int AnswerCharacterLimit,
    TimeSpan AttemptTimeout,
    TimeSpan TotalBudget,
    int MaxRetries);