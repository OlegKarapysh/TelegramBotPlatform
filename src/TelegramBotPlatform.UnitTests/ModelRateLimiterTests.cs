using FluentResults;
using TelegramBotPlatform.Application.Models;
using TelegramBotPlatform.Public.Models;

namespace TelegramBotPlatform.UnitTests;

/// <summary>
/// The rolling window at both scopes, driven across its boundary by a clock the test moves rather than by
/// waiting out a minute.
/// <para>
/// Two properties carry the weight here. The window is <b>rolling</b>, so an allowance returns gradually as
/// individual attempts age out rather than all at once on a boundary — which is what makes an operator's
/// copied-across provider number mean what it says. And the platform ceiling is checked <b>first</b>, so a
/// saturated platform is never reported as whichever bot happened to ask next.
/// </para>
/// </summary>
public sealed class ModelRateLimiterTests
{
    private const long BotId = 7;
    private const long OtherBotId = 8;

    [Fact]
    public void TryAcquire_AllowsUpToTheBotsLimit()
    {
        var limiter = CreateLimiter(botLimit: 3);

        var outcomes = Acquire(limiter, botLimit: 3, times: 3);

        Assert.All(outcomes, outcome => Assert.True(outcome.IsSuccess));
    }

    [Fact]
    public void TryAcquire_RefusesTheOneOverTheBotsLimit_NamingThatCeiling()
    {
        var limiter = CreateLimiter(botLimit: 2);
        Acquire(limiter, botLimit: 2, times: 2);

        var result = limiter.TryAcquire(BotId, botRequestsPerMinute: 2);

        var failure = Assert.IsType<RateLimitedError>(result.Errors.Single());
        Assert.Equal(RateLimitCeiling.Bot, failure.Ceiling);
    }

    [Fact]
    public void TryAcquire_AllowsTheBotAgain_AsAttemptsAgeOutOfTheWindow()
    {
        var clock = new TestTimeProvider();
        var limiter = CreateLimiter(botLimit: 2, clock: clock);
        Acquire(limiter, botLimit: 2, times: 2);
        clock.Advance(TimeSpan.FromSeconds(61));

        var result = limiter.TryAcquire(BotId, botRequestsPerMinute: 2);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public void TryAcquire_ReturnsTheAllowanceGradually_NotAllAtAWindowBoundary()
    {
        var clock = new TestTimeProvider();
        var limiter = CreateLimiter(botLimit: 2, clock: clock);
        limiter.TryAcquire(BotId, botRequestsPerMinute: 2);
        clock.Advance(TimeSpan.FromSeconds(30));
        limiter.TryAcquire(BotId, botRequestsPerMinute: 2);
        clock.Advance(TimeSpan.FromSeconds(31));

        var afterTheFirstAgedOut = Acquire(limiter, botLimit: 2, times: 2);

        // The first attempt has aged out and the second has not, so exactly one slot is back. Fixed buckets
        // would have returned both here and allowed a 2x burst across the boundary.
        Assert.True(afterTheFirstAgedOut[0].IsSuccess);
        Assert.True(afterTheFirstAgedOut[1].IsFailed);
    }

    [Fact]
    public void TryAcquire_CountsEachBotSeparately()
    {
        var limiter = CreateLimiter(botLimit: 1);
        limiter.TryAcquire(BotId, botRequestsPerMinute: 1);

        var result = limiter.TryAcquire(OtherBotId, botRequestsPerMinute: 1);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public void TryAcquire_RefusesEveryBot_WhenThePlatformCeilingIsReached()
    {
        var limiter = CreateLimiter(botLimit: 100, platformLimit: 2);
        limiter.TryAcquire(BotId, botRequestsPerMinute: 100);
        limiter.TryAcquire(OtherBotId, botRequestsPerMinute: 100);

        var result = limiter.TryAcquire(OtherBotId, botRequestsPerMinute: 100);

        // Named as the platform's, not the bot's: an operator told this bot hit its own limit would raise a
        // number that was never binding, see no change, and have nothing pointing at the real constraint.
        var failure = Assert.IsType<RateLimitedError>(result.Errors.Single());
        Assert.Equal(RateLimitCeiling.Platform, failure.Ceiling);
    }

    [Fact]
    public void TryAcquire_ChecksThePlatformCeilingFirst_EvenWhenTheBotIsAlsoAtItsLimit()
    {
        var limiter = CreateLimiter(botLimit: 1, platformLimit: 1);
        limiter.TryAcquire(BotId, botRequestsPerMinute: 1);

        var result = limiter.TryAcquire(BotId, botRequestsPerMinute: 1);

        Assert.Equal(RateLimitCeiling.Platform, Assert.IsType<RateLimitedError>(result.Errors.Single()).Ceiling);
    }

    [Fact]
    public void TryAcquire_DoesNotSpendAPlatformSlot_OnARequestTheBotsOwnLimitRefused()
    {
        var limiter = CreateLimiter(botLimit: 1, platformLimit: 3);
        limiter.TryAcquire(BotId, botRequestsPerMinute: 1);
        limiter.TryAcquire(BotId, botRequestsPerMinute: 1);
        limiter.TryAcquire(BotId, botRequestsPerMinute: 1);

        var otherBot = Acquire(limiter, botLimit: 1, times: 1, botId: OtherBotId);

        // One bot exhausting its own allowance must not eat the platform's on everyone else's behalf — the
        // ceiling is the single deliberate exception to per-bot isolation, and only for calls actually made.
        Assert.True(otherBot.Single().IsSuccess);
    }

    private static ModelRateLimiter CreateLimiter(
        int botLimit, int platformLimit = 1000, TestTimeProvider? clock = null) =>
        new(clock ?? new TestTimeProvider(),
            new ModelDefaults(
                PlatformRequestsPerMinute: platformLimit,
                RequestsPerMinute: botLimit,
                ContextCharacterLimit: 8000,
                AnswerCharacterLimit: 2000,
                AttemptTimeout: TimeSpan.FromSeconds(60),
                TotalBudget: TimeSpan.FromSeconds(120),
                MaxRetries: 3));

    private static IReadOnlyList<Result> Acquire(
        ModelRateLimiter limiter, int botLimit, int times, long botId = BotId) =>
        Enumerable.Range(0, times).Select(_ => limiter.TryAcquire(botId, botLimit)).ToArray();
}