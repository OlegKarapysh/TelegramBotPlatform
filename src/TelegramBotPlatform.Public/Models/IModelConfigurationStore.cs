namespace TelegramBotPlatform.Public.Models;

/// <summary>
/// The durable store of per-bot model configuration (schema <c>platform</c>). Pure persistence — structural
/// validation is the caller's (<c>ModelConfigurationService</c>'s) job, following the
/// <see cref="Bots.IBotRegistry"/> precedent.
/// <para>
/// Non-secret throughout, which is why this one sits in the plugin SDK assembly while the credential store
/// does not: there is nothing here a behavior could learn that would matter.
/// </para>
/// </summary>
public interface IModelConfigurationStore
{
    Task<BotModelConfiguration?> Get(long botId, CancellationToken cancellationToken = default);

    /// <summary>Sets or replaces the bot's configuration, preserving the original <c>CreatedAt</c> on a replace.</summary>
    Task<BotModelConfiguration> Set(long botId, BotModelSettings settings, CancellationToken cancellationToken = default);

    /// <summary>Removes it. Answers whether there was one — removing nothing is not a failure.</summary>
    Task<bool> Remove(long botId, CancellationToken cancellationToken = default);
}

/// <summary>
/// What an operator sets for one bot. Only <paramref name="Model"/> is required; <b>every other limit is
/// null when the operator did not set it</b>, and falls back to the platform default at resolution time
/// rather than being copied in here. That is what lets moving a platform default move every bot that never
/// overrode it, and stops a row silently freezing a default that has since changed.
/// </summary>
/// <param name="Model">The provider's model id. Structurally validated only — whether it exists is a provider fact.</param>
/// <param name="SystemPrompt">
/// The bot's prompt. <b>Not a default-override like the rest: it is an override outright.</b> Set, it is the
/// bot's prompt and the behavior's is discarded in full; null, the behavior owns this bot's prompt. There is
/// deliberately no platform-default prompt to fall back to — a platform-wide personality is the one thing
/// neither audience wants.
/// </param>
public sealed record BotModelSettings(
    string Model,
    string? SystemPrompt = null,
    float? Temperature = null,
    float? TopP = null,
    int? RequestsPerMinute = null,
    int? ContextCharacterLimit = null,
    int? AnswerCharacterLimit = null,
    TimeSpan? AttemptTimeout = null,
    TimeSpan? TotalBudget = null,
    int? MaxRetries = null);

/// <summary>One bot's stored configuration: what the operator set, and when.</summary>
public sealed record BotModelConfiguration(
    long BotId, BotModelSettings Settings, DateTime CreatedAt, DateTime UpdatedAt);