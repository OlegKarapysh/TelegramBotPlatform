namespace TelegramBotPlatform.Persistence.Entities;

/// <summary>
/// What a bot needs to talk to a model. Operator-owned, resolved on every request, and it never contains a
/// credential — those live in <see cref="ModelCredentialEntity"/>.
/// <para>
/// Every limit is nullable because a row stores only what the operator set <em>for this bot</em>; unset
/// falls back to the platform defaults at resolution time. <see cref="SystemPrompt"/> is nullable for a
/// different reason, and the difference matters: it falls back not to a configured default but to the
/// behavior's own per-request prompt.
/// </para>
/// </summary>
public sealed class BotModelConfigurationEntity
{
    public long BotId { get; set; }
    public required string Model { get; set; }
    public string? SystemPrompt { get; set; }
    public float? Temperature { get; set; }
    public float? TopP { get; set; }
    public int? RequestsPerMinute { get; set; }
    public int? ContextCharacterLimit { get; set; }
    public int? AnswerCharacterLimit { get; set; }
    public TimeSpan? AttemptTimeout { get; set; }
    public TimeSpan? TotalBudget { get; set; }
    public int? MaxRetries { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}