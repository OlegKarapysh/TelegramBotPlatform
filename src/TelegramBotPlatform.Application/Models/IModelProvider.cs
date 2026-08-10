namespace TelegramBotPlatform.Application.Models;

/// <summary>
/// One round trip to a model provider. Everything above it — limits, context reduction, retry, the two
/// deadlines, metering, failure classification and the health signal — belongs to
/// <c>ModelCompletionService</c>, so an implementation of this port is a thin adapter and nothing more.
/// <para>
/// <b>This interface deliberately does not live in <c>TelegramBotPlatform.Public</c></b>, unlike every other
/// cross-layer seam in this repo. A plugin references only that assembly, and
/// <c>IBotUpdateContext.Services</c> hands every plugin the container — so declaring a credential-bearing
/// service under a type a plugin can name would make
/// <c>context.Services.GetService&lt;IModelProvider&gt;()</c> a one-line bypass of both "no credential is
/// reachable from behavior code" and every per-bot limit. Infrastructure already references Application, so
/// the port is legal here and simply unnameable from a plugin.
/// </para>
/// </summary>
public interface IModelProvider
{
    /// <summary>
    /// Obligations on every implementation:
    /// <list type="number">
    /// <item>Classify every failure into a <see cref="ModelError"/> subtype; never let a provider exception escape.</item>
    /// <item>Report usage exactly as the provider did. If it reported none, return <c>ModelUsage(0, 0)</c> — never estimate.</item>
    /// <item>Never log the credential at any level, including inside exception detail. Log an exception's type and message only.</item>
    /// <item>Never log turn content or answer text, at any level.</item>
    /// <item>Honour <paramref name="cancellationToken"/> — the per-attempt deadline arrives as cancellation.</item>
    /// <item>Return <see cref="UnsupportedResponseError"/> for a tool-call request, a non-text part or an empty answer — never a crash, never an empty string.</item>
    /// <item>Do not retry. Retry, backoff and the total budget belong to the caller.</item>
    /// </list>
    /// </summary>
    Task<Result<ProviderCompletion>> Complete(
        ProviderRequest request, ProviderCredential credential, CancellationToken cancellationToken);
}

/// <summary>
/// One resolved request. Everything here has already been decided by the platform: the model and generation
/// settings come from the bot's configuration, and <see cref="SystemPrompt"/> is the single winner of prompt
/// resolution — never a blend of the operator's and the behavior's.
/// </summary>
public sealed record ProviderRequest(
    string Model, string? SystemPrompt, IReadOnlyList<ModelTurn> Turns, float? Temperature, float? TopP);

/// <summary>
/// The resolved credential, plus which rung of the ladder it came from so a rejection can name it.
/// <para>
/// It is a <b>parameter of the call rather than constructor state</b>, on purpose: a provider instance
/// therefore holds no secret, so even a reflective resolve of one yields an object with nothing in it worth
/// having.
/// </para>
/// </summary>
public sealed record ProviderCredential(string ApiKey, CredentialScope Scope);

/// <summary>The provider's answer, before the platform bounds it to the bot's answer character limit.</summary>
public sealed record ProviderCompletion(string Text, ModelUsage Usage);