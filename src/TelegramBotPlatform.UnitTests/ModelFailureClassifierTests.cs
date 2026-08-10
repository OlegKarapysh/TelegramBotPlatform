using TelegramBotPlatform.Application.Models;
using TelegramBotPlatform.Public.Models;

namespace TelegramBotPlatform.UnitTests;

/// <summary>
/// The whole failure matrix, one row per category, for both questions the platform asks of a failure.
/// <para>
/// Written as data rather than as prose because the table <em>is</em> the specification: three separate
/// consumers act on these two answers, and a category quietly moving from one column to the other is not
/// visible in any test that only checks the failure a behavior was handed. The three
/// <see cref="RateLimitedError"/> rows are the ones worth reading twice — the same category answers
/// differently to both questions depending on who imposed the limit.
/// </para>
/// </summary>
public sealed class ModelFailureClassifierTests
{
    [Theory]
    [MemberData(nameof(Retryability))]
    public void IsRetryable_AnswersForEveryCategory(ModelError error, bool expected) =>
        Assert.Equal(expected, ModelFailureClassifier.IsRetryable(error));

    [Theory]
    [MemberData(nameof(HealthCounting))]
    public void CountsAgainstHealth_AnswersForEveryCategory(ModelError error, bool expected) =>
        Assert.Equal(expected, ModelFailureClassifier.CountsAgainstHealth(error));

    /// <summary>
    /// Only an unchanged request that could plausibly succeed next time is retryable. Everything else would
    /// multiply the cost of a mistake without changing its outcome.
    /// </summary>
    public static TheoryData<ModelError, bool> Retryability() => new()
    {
        { new NotConfiguredError("no configuration"), false },
        { new InvalidCredentialError("rejected", CredentialScope.Platform), false },
        { new UnknownModelError("no such model", "gpt-4o-mini"), false },
        { new RateLimitedError("the bot's own limit", RateLimitCeiling.Bot), false },
        { new RateLimitedError("the platform ceiling", RateLimitCeiling.Platform), false },
        // Ceiling is null: the PROVIDER throttled us, and waiting is exactly the right response.
        { new RateLimitedError("the provider throttled us"), true },
        { new TemporarilyUnavailableError("provider down"), true },
        { new TimedOutError("attempt deadline"), true },
        { new RefusedError("declined on content grounds"), false },
        { new InputTooLongError("too long"), false },
        { new InputTooLongError("prompt alone too long", PromptSource.Operator), false },
        { new UnsupportedResponseError("tool call"), false }
    };

    /// <summary>
    /// Count it when the platform tried to obtain an answer and could not — plus the three configuration
    /// faults, where the bot cannot answer anyone and the flag is what surfaces that on the bots list.
    /// </summary>
    public static TheoryData<ModelError, bool> HealthCounting() => new()
    {
        { new NotConfiguredError("no configuration"), true },
        { new InvalidCredentialError("rejected", CredentialScope.Platform), true },
        { new UnknownModelError("no such model", "gpt-4o-mini"), true },
        // The two the fleet-wide reading turns on: a bot obeying its own limit, and a bot held back by the
        // platform ceiling, are cost controls working — not evidence of an outage. Counting the second would
        // mark the ENTIRE fleet failing the moment the ceiling saturated.
        { new RateLimitedError("the bot's own limit", RateLimitCeiling.Bot), false },
        { new RateLimitedError("the platform ceiling", RateLimitCeiling.Platform), false },
        { new RateLimitedError("the provider throttled us"), true },
        { new TemporarilyUnavailableError("provider down"), true },
        { new TimedOutError("attempt deadline"), true },
        { new RefusedError("declined on content grounds"), false },
        { new InputTooLongError("too long"), false },
        { new InputTooLongError("prompt alone too long", PromptSource.Behavior), false },
        { new UnsupportedResponseError("tool call"), true }
    };
}