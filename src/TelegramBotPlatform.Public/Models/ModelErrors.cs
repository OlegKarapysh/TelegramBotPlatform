namespace TelegramBotPlatform.Public.Models;

/// <summary>
/// The kinds of failure the model seam distinguishes, as types rather than message text.
/// <para>
/// Three consumers act on the category rather than merely reporting it — a behavior choosing what to tell
/// its user, the platform deciding whether an attempt is worth retrying, and the platform deciding whether
/// the failure says anything about the bot's health. That is exactly the case a recognisable phrase should
/// not be asked to carry: a reworded message, or a second provider phrasing things its own way, would
/// silently change all three decisions.
/// </para>
/// </summary>
public abstract class ModelError(string message) : Error(message);

/// <summary>
/// The bot has no model configuration, or no credential at either scope. A configuration fault rather than
/// an outage: nothing about the request would make it succeed, and the bot cannot answer anyone until an
/// operator acts.
/// </summary>
public sealed class NotConfiguredError(string message) : ModelError(message);

/// <summary>
/// The provider rejected the credential. Carries <see cref="Scope"/> — the rung of the resolution ladder
/// the request actually used — because a credential is never verified when it is set (that would make
/// configuring the platform depend on the provider being up), so this failure is the first and only place
/// the operator learns which of the two possible credentials to correct.
/// </summary>
public sealed class InvalidCredentialError(string message, CredentialScope scope) : ModelError(message)
{
    public CredentialScope Scope { get; } = scope;
}

/// <summary>
/// The configured model is unknown to the provider, or this account cannot reach it. Carries the model name
/// because it is a provider fact that structural validation at the write deliberately cannot check.
/// </summary>
public sealed class UnknownModelError(string message, string model) : ModelError(message)
{
    public string Model { get; } = model;
}

/// <summary>
/// The request was refused for exceeding a per-minute rate.
/// <para>
/// <see cref="Ceiling"/> is <b>nullable on purpose, and the null is load-bearing</b>: it names the platform
/// limit responsible when the platform refused the request itself, and is null when the <em>provider</em>
/// throttled us. There is no third attribution value and no separate category — the absence of an
/// attribution <em>is</em> the signal that no platform limit was the binding one.
/// </para>
/// </summary>
public sealed class RateLimitedError(string message, RateLimitCeiling? ceiling = null) : ModelError(message)
{
    public RateLimitCeiling? Ceiling { get; } = ceiling;
}

/// <summary>The provider was unreachable or returned a server error. Transient, so worth retrying.</summary>
public sealed class TemporarilyUnavailableError(string message) : ModelError(message);

/// <summary>An attempt's deadline, or the whole operation's budget, elapsed before an answer arrived.</summary>
public sealed class TimedOutError(string message) : ModelError(message);

/// <summary>
/// The provider refused to answer on content grounds. Not a platform fault and not the bot's: retrying an
/// unchanged request cannot change the outcome, and it says nothing about whether the bot is healthy.
/// </summary>
public sealed class RefusedError(string message) : ModelError(message);

/// <summary>
/// The submission was too long: either the provider rejected it, or the effective system prompt alone
/// exceeded the bot's context bound before any provider call was made.
/// <para>
/// <see cref="Source"/> follows the same nullable pattern as <see cref="RateLimitedError.Ceiling"/> one
/// level down. It names <em>which</em> prompt would not fit when the prompt was the problem, and is null
/// when the provider rejected the whole submission — in which case the conversation, not the prompt, is
/// what to look at. With two possible prompt owners and a behavior's text not displayable in advance, a
/// bare "too long" would leave an operator shortening their own prompt on a bot that has none.
/// </para>
/// </summary>
public sealed class InputTooLongError(string message, PromptSource? source = null) : ModelError(message)
{
    public PromptSource? Source { get; } = source;
}

/// <summary>
/// The provider answered with something this platform does not support: a tool call, a non-text part, or an
/// empty answer. Reported rather than passed on as an empty string, so a behavior can never mistake
/// "nothing came back" for a real reply.
/// </summary>
public sealed class UnsupportedResponseError(string message) : ModelError(message);

// The two below are configuration failures rather than runtime ones: they are answered to an operator by
// the admin API, not to a behavior by the seam. They live here so the whole Model* error family stays in one
// file, and they are mapped BY TYPE — which is the point of giving them types at all.

/// <summary>The bot has no model configuration to read or remove.</summary>
public sealed class ModelConfigurationNotFoundError(string message) : ModelError(message);

/// <summary>
/// The configuration cannot be taken away because the bot's assigned behavior declares it cannot function
/// without one. Carries the blocking bot ids both in <see cref="BotIds"/> and as <c>bots</c> metadata, so
/// tooling need not parse the message — the same shape <c>BehaviorInUseError</c> already uses.
/// </summary>
public sealed class ModelConfigurationInUseError : ModelError
{
    public ModelConfigurationInUseError(string message, IReadOnlyList<long> botIds)
        : base(message)
    {
        BotIds = botIds;
        WithMetadata("bots", botIds);
    }

    public IReadOnlyList<long> BotIds { get; }
}

/// <summary>Which platform limit refused a request. Null on a <see cref="RateLimitedError"/> means the provider throttled us.</summary>
public enum RateLimitCeiling
{
    Bot,
    Platform
}

/// <summary>Which rung of the credential resolution ladder answered: the bot's own, or the platform default.</summary>
public enum CredentialScope
{
    Bot,
    Platform
}

/// <summary>
/// Who owns the system prompt for a request: the operator, when they have configured one on the bot, or the
/// behavior otherwise. Reported both on <see cref="InputTooLongError"/> and by the bot's configuration
/// read-back, so an operator meets the same two words in the failure and in the configuration.
/// </summary>
public enum PromptSource
{
    Operator,
    Behavior
}