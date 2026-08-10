namespace TelegramBotPlatform.Application.Models;

/// <summary>
/// The durable store of provider credentials, at two scopes: one platform default and at most one override
/// per bot. Pure persistence — encryption is the caller's (<c>ModelCredentialService</c>'s) job, which is
/// why every value crossing this interface is <b>ciphertext</b>.
/// <para>
/// Like <see cref="IModelProvider"/>, this deliberately does not live in
/// <c>TelegramBotPlatform.Public</c>: a plugin must not be able to so much as name a credential-bearing
/// service, and the container is reachable from every behavior.
/// </para>
/// <para>
/// The two scopes get their own methods rather than a <c>(scope, botId)</c> pair, so the one invalid
/// combination — a bot-scoped row with no bot — cannot be expressed.
/// </para>
/// </summary>
public interface IModelCredentialStore
{
    /// <summary>Sets or replaces the platform default. Idempotent.</summary>
    Task SetPlatform(byte[] encryptedValue, CancellationToken cancellationToken = default);

    /// <summary>Sets or replaces one bot's own credential. Idempotent.</summary>
    Task SetForBot(long botId, byte[] encryptedValue, CancellationToken cancellationToken = default);

    /// <summary>Removes the platform default. Answers whether there was one — removing nothing is not a failure.</summary>
    Task<bool> RemovePlatform(CancellationToken cancellationToken = default);

    /// <summary>Removes one bot's own credential, leaving it to fall back to the platform default.</summary>
    Task<bool> RemoveForBot(long botId, CancellationToken cancellationToken = default);

    /// <summary>The platform default row, or null. Backs the "is one configured, and when did it change" read.</summary>
    Task<StoredModelCredential?> GetPlatform(CancellationToken cancellationToken = default);

    /// <summary>
    /// The credential this bot's requests would use: its own row if it has one, else the platform default,
    /// else null. The scope travels back with it so a provider rejecting the key can name which of the two
    /// an operator has to correct — the only place they can learn it, since a credential is never verified
    /// when it is set.
    /// </summary>
    Task<StoredModelCredential?> Resolve(long botId, CancellationToken cancellationToken = default);
}

/// <summary>A stored credential as it sits at rest: still encrypted, and tagged with the scope it came from.</summary>
public sealed record StoredModelCredential(CredentialScope Scope, byte[] EncryptedValue, DateTime UpdatedAt);