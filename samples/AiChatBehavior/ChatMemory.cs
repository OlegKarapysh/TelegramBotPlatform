using System.Collections.Concurrent;
using TelegramBotPlatform.Public.Models;

namespace AiChatBehavior;

/// <summary>
/// The conversation each chat is having, remembered by the behavior rather than by the platform.
/// <para>
/// <b>This is in-process and deliberately so.</b> It lives in memory, is lost when the host restarts or when
/// this package is replaced, and is not shared between instances. That is not an oversight to fix later: the
/// platform stores no user message and no model answer anywhere durable, so a behavior that wanted
/// conversation to survive a restart would have to bring its own storage and take on that responsibility
/// knowingly.
/// </para>
/// <para>
/// Scoped per <c>(botId, chatId)</c>. Two chats never see each other's history, and neither do two bots
/// sharing this behavior — the key is what makes that true rather than any check.
/// </para>
/// </summary>
public sealed class ChatMemory
{
    /// <summary>
    /// How many turns are kept per chat. A bound belongs here as well as on the platform's side: the
    /// platform will reduce an over-long submission anyway, but doing it here means the oldest turns are
    /// dropped by the party that knows they are the least interesting.
    /// </summary>
    public const int MaxTurns = 20;

    private readonly ConcurrentDictionary<(long BotId, long ChatId), List<ModelTurn>> _byChat = new();

    /// <summary>This chat's turns so far, oldest first.</summary>
    public IReadOnlyList<ModelTurn> Turns(long botId, long chatId) =>
        _byChat.TryGetValue((botId, chatId), out var turns) ? Snapshot(turns) : [];

    /// <summary>Appends a turn, dropping whole oldest turns once the bound is reached.</summary>
    public IReadOnlyList<ModelTurn> Remember(long botId, long chatId, ModelTurn turn)
    {
        var turns = _byChat.GetOrAdd((botId, chatId), _ => []);

        lock (turns)
        {
            turns.Add(turn);

            if (turns.Count > MaxTurns)
            {
                turns.RemoveRange(0, turns.Count - MaxTurns);
            }

            return [.. turns];
        }
    }

    /// <summary>Forgets one chat's history — what <c>/reset</c> does.</summary>
    public void Forget(long botId, long chatId) => _byChat.TryRemove((botId, chatId), out _);

    private static IReadOnlyList<ModelTurn> Snapshot(List<ModelTurn> turns)
    {
        lock (turns)
        {
            return [.. turns];
        }
    }
}