// Scoped to this file rather than added to GlobalUsings: this is the one type in Infrastructure that talks
// to EF directly, and it does so only because the port it implements cannot live in Persistence (below).
using Microsoft.EntityFrameworkCore;

namespace TelegramBotPlatform.Infrastructure.Models;

/// <summary>
/// The credential store over <see cref="PlatformDbContext"/>. Ciphertext in, ciphertext out — encryption is
/// <c>ModelCredentialService</c>'s job, so nothing here ever holds a key in the clear.
/// <para>
/// It sits in Infrastructure rather than beside <c>PostgresBotRegistry</c> in Persistence, which is the one
/// place this feature departs from the store layout, for a reason that is worth stating: the port must not
/// be nameable by a plugin, so it lives in Application — and Persistence references only the plugin SDK
/// assembly, so it cannot implement something declared there. Infrastructure already references both, so
/// this placement adds no layer edge.
/// </para>
/// </summary>
public sealed class ModelCredentialStore(PlatformDbContext dbContext) : IModelCredentialStore
{
    public Task SetPlatform(byte[] encryptedValue, CancellationToken cancellationToken = default) =>
        Set(CredentialScope.Platform, botId: null, encryptedValue, cancellationToken);

    public Task SetForBot(long botId, byte[] encryptedValue, CancellationToken cancellationToken = default) =>
        Set(CredentialScope.Bot, botId, encryptedValue, cancellationToken);

    public Task<bool> RemovePlatform(CancellationToken cancellationToken = default) =>
        Remove(CredentialScope.Platform, botId: null, cancellationToken);

    public Task<bool> RemoveForBot(long botId, CancellationToken cancellationToken = default) =>
        Remove(CredentialScope.Bot, botId, cancellationToken);

    public async Task<StoredModelCredential?> GetPlatform(CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.ModelCredentials
            .AsNoTracking()
            .SingleOrDefaultAsync(credential => credential.Scope == CredentialScope.Platform, cancellationToken);

        return entity is null ? null : ToDto(entity);
    }

    public async Task<StoredModelCredential?> Resolve(long botId, CancellationToken cancellationToken = default)
    {
        // Both rungs in one round trip, then ordered in memory — the ladder is two rows at most, and doing
        // it this way means a bot with its own credential costs the same query as one without.
        var candidates = await dbContext.ModelCredentials
            .AsNoTracking()
            .Where(credential =>
                (credential.Scope == CredentialScope.Bot && credential.BotId == botId)
                || credential.Scope == CredentialScope.Platform)
            .ToListAsync(cancellationToken);

        var resolved = candidates.FirstOrDefault(credential => credential.Scope == CredentialScope.Bot)
            ?? candidates.FirstOrDefault(credential => credential.Scope == CredentialScope.Platform);

        return resolved is null ? null : ToDto(resolved);
    }

    // Set and Remove both read the row before writing it, and an operator replacing a credential while
    // another request removes it is enough to make the row change in between. Left unguarded that surfaced
    // as an unhandled DbUpdateConcurrencyException — a 500 from a route whose contract is an idempotent 204.
    // ConcurrentWrite re-reads and re-applies instead, so the outcome is the end state the caller asked for.
    private Task Set(
        CredentialScope scope, long? botId, byte[] encryptedValue, CancellationToken cancellationToken) =>
        ConcurrentWrite.Run(
            async token =>
            {
                var now = DateTime.UtcNow;
                var entity = await Find(scope, botId, token);

                if (entity is null)
                {
                    dbContext.ModelCredentials.Add(new ModelCredentialEntity
                    {
                        Scope = scope,
                        BotId = botId,
                        EncryptedValue = encryptedValue,
                        CreatedAt = now,
                        UpdatedAt = now
                    });
                }
                else
                {
                    entity.EncryptedValue = encryptedValue;
                    entity.UpdatedAt = now;
                }

                await dbContext.SaveChangesAsync(token);
            },
            cancellationToken);

    private Task<bool> Remove(CredentialScope scope, long? botId, CancellationToken cancellationToken) =>
        ConcurrentWrite.Run(
            async token =>
            {
                var entity = await Find(scope, botId, token);
                if (entity is null)
                {
                    // Either it was never set or a concurrent remove got there first. The caller's end state
                    // holds either way, and nothing reads this answer to decide a status code.
                    return false;
                }

                dbContext.ModelCredentials.Remove(entity);
                await dbContext.SaveChangesAsync(token);

                return true;
            },
            cancellationToken);

    private Task<ModelCredentialEntity?> Find(
        CredentialScope scope, long? botId, CancellationToken cancellationToken) =>
        dbContext.ModelCredentials.SingleOrDefaultAsync(
            credential => credential.Scope == scope && credential.BotId == botId, cancellationToken);

    private static StoredModelCredential ToDto(ModelCredentialEntity entity) =>
        new(entity.Scope, entity.EncryptedValue, entity.UpdatedAt);
}