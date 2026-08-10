namespace TelegramBotPlatform.Application.Models;

/// <summary>
/// Provider credentials at two scopes: one platform default, and an optional override per bot.
/// <para>
/// <b>Write-only from the operator's perspective.</b> A credential goes in, and what comes back out is only
/// ever whether one is configured, at which scope, and when it last changed — never the value. The one place
/// a plaintext key leaves this service is into a <c>ProviderCredential</c> on its way to the provider.
/// </para>
/// <para>
/// <b>Nothing here calls the provider.</b> A credential is never verified when it is set: configuring the
/// platform must not depend on the provider being reachable, and an operator has to be able to set a key
/// while the provider is down. The cost — a mistyped key looks accepted until a user hits it — is paid for
/// by <see cref="InvalidCredentialError.Scope"/>, which names the rung that was actually used.
/// </para>
/// </summary>
public sealed class ModelCredentialService(
    IModelCredentialStore store, IBotRegistry botRegistry, ITokenProtector tokenProtector)
{
    /// <summary>Sets or replaces the platform default. Replacing takes effect on the next request, with no restart.</summary>
    public async Task<Result> SetPlatform(string apiKey, CancellationToken cancellationToken = default)
    {
        if (Blank(apiKey) is { } invalid)
        {
            return invalid;
        }

        await store.SetPlatform(tokenProtector.Protect(apiKey), cancellationToken);

        return Result.Ok();
    }

    /// <summary>Sets or replaces one bot's own credential, which takes precedence for that bot's requests only.</summary>
    public async Task<Result> SetForBot(long botId, string apiKey, CancellationToken cancellationToken = default)
    {
        if (Blank(apiKey) is { } invalid)
        {
            return invalid;
        }

        if (await botRegistry.Get(botId, cancellationToken) is null)
        {
            return NotFound(botId);
        }

        await store.SetForBot(botId, tokenProtector.Protect(apiKey), cancellationToken);

        return Result.Ok();
    }

    /// <summary>Removes the platform default. Idempotent — removing one that was never set is not a failure.</summary>
    public async Task RemovePlatform(CancellationToken cancellationToken = default) =>
        await store.RemovePlatform(cancellationToken);

    /// <summary>Removes one bot's own credential, leaving it to fall back to the platform default.</summary>
    public async Task RemoveForBot(long botId, CancellationToken cancellationToken = default) =>
        await store.RemoveForBot(botId, cancellationToken);

    /// <summary>
    /// The credential this bot's requests will use, decrypted, together with the rung that answered:
    /// its own, else the platform default, else a <see cref="NotConfiguredError"/>.
    /// </summary>
    public async Task<Result<ResolvedCredential>> Resolve(
        long botId, CancellationToken cancellationToken = default)
    {
        var stored = await store.Resolve(botId, cancellationToken);
        if (stored is null)
        {
            return new NotConfiguredError(
                $"Bot {botId} has no model credential at either scope. Set the platform default with "
                + $"PUT /admin/model/credential, or one for this bot with PUT /admin/bots/{botId}/model/credential.");
        }

        return new ResolvedCredential(tokenProtector.Unprotect(stored.EncryptedValue), stored.Scope);
    }

    /// <summary>Whether a platform default is configured, and when it last changed. Never its value.</summary>
    public async Task<CredentialStatus> PlatformStatus(CancellationToken cancellationToken = default) =>
        Describe(await store.GetPlatform(cancellationToken));

    /// <summary>
    /// Whether this bot would find a credential, and <b>which rung would answer</b> — so the resolution
    /// order is legible from one call rather than reconstructed by hand from two.
    /// </summary>
    public async Task<CredentialStatus> BotStatus(long botId, CancellationToken cancellationToken = default) =>
        Describe(await store.Resolve(botId, cancellationToken));

    private static CredentialStatus Describe(StoredModelCredential? stored) =>
        stored is null ? new CredentialStatus(false, null, null) : new CredentialStatus(true, stored.Scope, stored.UpdatedAt);

    private static Error? Blank(string apiKey) =>
        string.IsNullOrWhiteSpace(apiKey) ? new Error("The API key must not be blank.") : null;

    private static Error NotFound(long botId) => new($"Bot {botId} was not found.");
}

/// <summary>A usable credential and the scope it came from, so a rejection can name which one to correct.</summary>
public sealed record ResolvedCredential(string ApiKey, CredentialScope Scope);

/// <summary>
/// Everything an operator may read back about a credential. Deliberately not the key: there is no route,
/// and no shape here, that could return one.
/// </summary>
public sealed record CredentialStatus(bool Configured, CredentialScope? Scope, DateTime? UpdatedAt);