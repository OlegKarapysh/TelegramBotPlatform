namespace TelegramBotPlatform.Application.Data;

/// <summary>
/// How many storage connections each bot currently holds, so one bot cannot exhaust a pool the whole fleet
/// depends on.
/// <para>
/// A <b>singleton</b>, and it has to be: the thing being bounded is concurrency <em>across</em> updates, and
/// every update is consumed in its own scope. A scoped counter would count to one and never refuse anything.
/// </para>
/// <para>
/// Per process, like <c>ModelRateLimiter</c> and <c>BotFailureCounter</c> — a limit of <i>n</i> becomes
/// <i>n × tasks</i>. Correct under the single-task deployment; scaling out needs a shared counter first.
/// </para>
/// </summary>
public sealed class StoreConnectionAllowance
{
    private readonly Lock _gate = new();
    private readonly Dictionary<long, int> _held = [];

    /// <summary>Takes one of this bot's allowance, or answers false when it has none left.</summary>
    public bool TryAcquire(long botId, int limit)
    {
        lock (_gate)
        {
            var held = _held.GetValueOrDefault(botId);
            if (held >= limit)
            {
                return false;
            }

            _held[botId] = held + 1;

            return true;
        }
    }

    public void Release(long botId)
    {
        lock (_gate)
        {
            var held = _held.GetValueOrDefault(botId);

            if (held <= 1)
            {
                _held.Remove(botId);
            }
            else
            {
                _held[botId] = held - 1;
            }
        }
    }

    /// <summary>Drops a bot's count entirely, so one brought back does not inherit a leak from before.</summary>
    public void Forget(long botId)
    {
        lock (_gate)
        {
            _held.Remove(botId);
        }
    }
}