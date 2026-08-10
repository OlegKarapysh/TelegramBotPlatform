namespace TelegramBotPlatform.Application.Models;

/// <summary>
/// The two questions the platform asks about a model failure, and the only place either is answered: is this
/// worth attempting again, and does it say anything about whether the bot is well?
/// <para>
/// They are separate switches because they disagree, and the disagreements are the interesting cases. A
/// <see cref="RefusedError"/> is not worth retrying and says nothing about the bot's health; a
/// <see cref="NotConfiguredError"/> is likewise not worth retrying but very much does. A
/// <see cref="RateLimitedError"/> answers differently to <em>both</em> questions depending on who imposed the
/// limit — see below.
/// </para>
/// <para>
/// Kept as pure functions over the category rather than as flags on the errors themselves: the categories are
/// part of the plugin SDK, and a behavior has no business being told what the platform intends to do about a
/// failure it is being handed.
/// </para>
/// </summary>
public static class ModelFailureClassifier
{
    /// <summary>
    /// Whether another attempt at an <b>unchanged</b> request could plausibly succeed.
    /// <para>
    /// Only the three transient categories qualify. Retrying anything else multiplies the cost of a mistake
    /// without changing its outcome — a rejected credential stays rejected, an unknown model stays unknown,
    /// and a submission the provider called too long is exactly as long the second time.
    /// </para>
    /// <para>
    /// The <see cref="RateLimitedError"/> split is the load-bearing one. A null
    /// <see cref="RateLimitedError.Ceiling"/> means the <em>provider</em> throttled us, which passes; a named
    /// ceiling means the <em>platform</em> refused before the port was reached, and retrying that would only
    /// ask the same limiter the same question — so the operation stops there with its retries unspent.
    /// </para>
    /// </summary>
    public static bool IsRetryable(ModelError error) => error switch
    {
        TemporarilyUnavailableError => true,
        TimedOutError => true,
        RateLimitedError { Ceiling: null } => true,
        _ => false
    };

    /// <summary>
    /// Whether this failure counts towards marking the bot <see cref="BotStatus.Failing"/>.
    /// <para>
    /// The rule in one sentence: <b>count it when the platform tried to obtain an answer and could not.</b>
    /// The three configuration faults count too — a bot with no configuration, a rejected credential or an
    /// unreachable model cannot answer anyone, and the health flag is what surfaces that on the bots list.
    /// </para>
    /// <para>
    /// The two that do not count report on the <em>request</em> rather than on the platform's ability to
    /// serve, and the third — a rate limit the platform imposed on itself — is a cost control working as
    /// designed. Counting it would mark a bot obeying its own configured limit as unwell, and would mark the
    /// <em>whole fleet</em> unwell at once whenever the platform-wide ceiling saturated, turning a deliberate
    /// control into a false fleet-wide outage signal.
    /// </para>
    /// </summary>
    public static bool CountsAgainstHealth(ModelError error) => error switch
    {
        NotConfiguredError => true,
        InvalidCredentialError => true,
        UnknownModelError => true,
        TemporarilyUnavailableError => true,
        TimedOutError => true,
        UnsupportedResponseError => true,
        RateLimitedError { Ceiling: null } => true,
        RateLimitedError => false,
        RefusedError => false,
        InputTooLongError => false,
        // The configuration-time errors (ModelConfigurationNotFoundError, ModelConfigurationInUseError) are
        // answered to an operator by the admin API and never reach a bot's update, so nothing about a bot's
        // health follows from them.
        _ => false
    };
}