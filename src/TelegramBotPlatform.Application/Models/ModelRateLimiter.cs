namespace TelegramBotPlatform.Application.Models;

/// <summary>
/// The per-minute ceilings: one for every bot separately, and one for the platform underneath all of them.
/// <para>
/// A <b>rolling</b> window rather than fixed buckets, because that is the unit providers publish their own
/// limits in — an operator copies their account's number across and gets that number, not twice it across a
/// boundary. The window is a queue of attempt timestamps per key, trimmed on each check.
/// </para>
/// <para>
/// <b>Per process</b>, and that is a real limitation rather than an implementation detail: a platform ceiling
/// of <c>N</c> becomes <c>N × tasks</c> the moment a second instance runs, with neither aware of the other.
/// Correct under this platform's single-task deployment; scaling out needs a shared counter first.
/// </para>
/// </summary>
public sealed class ModelRateLimiter(TimeProvider timeProvider, ModelDefaults defaults)
{
    private static readonly TimeSpan _window = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private readonly Dictionary<long, Queue<DateTimeOffset>> _byBot = [];
    private readonly Queue<DateTimeOffset> _platform = new();

    /// <summary>
    /// Takes one permit for <paramref name="botId"/>, or refuses and names the ceiling that was binding.
    /// <para>
    /// <b>The platform ceiling is checked first</b>, and neither counter is charged unless both pass. Asking
    /// the bot first would report a saturated platform as whichever bot happened to ask next — the operator
    /// would raise that bot's limit, see no change, and have nothing pointing at the real constraint. It also
    /// means a bot refused by its own limit does not spend a slot of the platform's.
    /// </para>
    /// </summary>
    public Result TryAcquire(long botId, int botRequestsPerMinute)
    {
        var now = timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (CountInWindow(_platform, now) >= defaults.PlatformRequestsPerMinute)
            {
                return new RateLimitedError(
                    $"The platform-wide ceiling of {defaults.PlatformRequestsPerMinute} model requests per "
                    + "minute has been reached; this request was refused without calling the provider.",
                    RateLimitCeiling.Platform);
            }

            var bot = WindowFor(botId);
            if (CountInWindow(bot, now) >= botRequestsPerMinute)
            {
                return new RateLimitedError(
                    $"Bot {botId} has reached its limit of {botRequestsPerMinute} model requests per minute; "
                    + "this request was refused without calling the provider.",
                    RateLimitCeiling.Bot);
            }

            _platform.Enqueue(now);
            bot.Enqueue(now);

            return Result.Ok();
        }
    }

    /// <summary>
    /// Drops the window this bot no longer needs — a bot that has been removed, so its entry does not sit in
    /// the dictionary for the lifetime of the process. Its allowance would have expired within the minute in
    /// any case; this is tidiness, not correctness.
    /// </summary>
    public void Forget(long botId)
    {
        lock (_gate)
        {
            _byBot.Remove(botId);
        }
    }

    private Queue<DateTimeOffset> WindowFor(long botId)
    {
        if (!_byBot.TryGetValue(botId, out var window))
        {
            window = new Queue<DateTimeOffset>();
            _byBot[botId] = window;
        }

        return window;
    }

    /// <summary>Trims everything that has rolled out of the window and answers what is left inside it.</summary>
    private static int CountInWindow(Queue<DateTimeOffset> window, DateTimeOffset now)
    {
        var cutoff = now - _window;

        while (window.TryPeek(out var attempt) && attempt <= cutoff)
        {
            window.Dequeue();
        }

        return window.Count;
    }
}