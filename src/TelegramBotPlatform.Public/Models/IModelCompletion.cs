namespace TelegramBotPlatform.Public.Models;

/// <summary>
/// A stateless model completion for the bot whose update is being handled. The platform contributes the
/// bot's model, generation settings, credential, limits and failure handling; the behavior contributes the
/// turns it wants answered and, when the operator has not configured one, the system prompt.
/// <para>
/// Reached from <c>IBotUpdateContext.Model</c>, so a request always resolves against the bot the update
/// arrived for — a behavior cannot supply or override the credential, the model, or the generation
/// settings, and no provider-specific type or name appears anywhere on this surface.
/// </para>
/// <para>
/// Every expected failure is a <see cref="ModelError"/> carried on the result; the seam does not throw for
/// them. The one exception is <see cref="OperationCanceledException"/>, which propagates when the update
/// itself is cancelled (the bot was disabled or removed, or the host is shutting down) — there is no longer
/// anyone to report a failure to.
/// </para>
/// </summary>
public interface IModelCompletion
{
    Task<Result<ModelAnswer>> Complete(ModelRequest request, CancellationToken cancellationToken);
}