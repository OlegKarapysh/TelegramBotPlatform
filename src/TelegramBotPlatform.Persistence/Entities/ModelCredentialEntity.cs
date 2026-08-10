namespace TelegramBotPlatform.Persistence.Entities;

/// <summary>
/// A provider credential at one of two scopes: the single platform default (<see cref="BotId"/> null) or one
/// bot's own override. Encrypted with the same Data Protection key ring as bot tokens, so it survives a
/// restart and compute replacement without being re-entered, and is never returned by any endpoint.
/// </summary>
public sealed class ModelCredentialEntity
{
    public long Id { get; set; }
    public CredentialScope Scope { get; set; }

    /// <summary>Set if and only if <see cref="Scope"/> is <see cref="CredentialScope.Bot"/>.</summary>
    public long? BotId { get; set; }

    public required byte[] EncryptedValue { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}