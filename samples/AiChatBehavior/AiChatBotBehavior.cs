using FluentResults;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;
using TelegramBotPlatform.Public.Behaviors;
using TelegramBotPlatform.Public.Models;

namespace AiChatBehavior;

/// <summary>
/// A sample behavior extension that holds a conversation through the platform's model seam. Build this
/// project, upload the resulting <c>AiChatBehavior.dll</c> via <c>POST /admin/behaviors</c>, then register a
/// bot with <c>behaviorKey: "ai-chat"</c> and a <c>model</c> object.
/// <para>
/// <b>Everything a model needs is the platform's.</b> This project references one assembly — the plugin SDK
/// — and contains no provider package, no HTTP client, no credential and no retry loop. The model, the
/// generation settings, the credential, the limits, the deadlines and the failure classification are all
/// resolved by the platform from the bot the update arrived for.
/// </para>
/// <para>
/// <b>The prompt below is only yours until an operator takes it over.</b> This behavior supplies a system
/// prompt with every request, and it is used — <em>unless</em> the operator has set one on the bot
/// (<c>PUT /admin/bots/{id}/model</c> with a <c>systemPrompt</c>). When they have, theirs replaces this one
/// entirely: not merged, not appended, not ordered after it. This behavior is not told and cannot tell.
/// </para>
/// <para>
/// That is the consequence most likely to surprise both audiences, so it is worth stating both ways round.
/// If you are an <b>author</b>: anything your prompt is load-bearing for — an output shape you parse, a
/// refusal rule you rely on — can be silently removed by an operator setting a personality. If you are an
/// <b>operator</b>: setting a prompt on a bot replaces whatever its behavior was asking the model to do.
/// Clearing it hands the prompt straight back, with no restart and no re-upload.
/// </para>
/// </summary>
public sealed class AiChatBotBehavior : IBotBehavior
{
    private const string ResetCommand = "/reset";

    private readonly ChatMemory _memory = new();

    public string Key => "ai-chat";

    public string DisplayName => "AI Chat";

    public string ContractVersion => BehaviorContractVersion.Current;

    /// <summary>
    /// Declared, so the platform refuses to register a bot against this behavior without a model and refuses
    /// to take that configuration away afterwards. Without it, such a bot would run and answer every single
    /// update with <em>not configured</em>.
    /// </summary>
    public bool RequiresModelConfiguration => true;

    public async Task HandleUpdate(IBotUpdateContext context, CancellationToken cancellationToken)
    {
        var message = context.Update.Message;
        if (message?.Text is not { } text)
        {
            return;
        }

        if (text.Trim().StartsWith(ResetCommand, StringComparison.OrdinalIgnoreCase))
        {
            _memory.Forget(context.BotId, message.Chat.Id);
            await context.Client.SendMessage(
                message.Chat.Id, "Forgotten — starting fresh.", cancellationToken: cancellationToken);

            return;
        }

        var turns = _memory.Remember(context.BotId, message.Chat.Id, new ModelTurn(ModelTurnRole.User, text));

        // Composed per request rather than declared once, which is what lets it depend on the update being
        // handled — here, on whether this is a private chat or a group.
        var prompt = message.Chat.Type == ChatType.Private
            ? "You are a concise, friendly assistant. Answer in at most three sentences."
            : "You are a concise assistant in a group chat. Answer only when addressed directly, in at most "
              + "three sentences.";

        var result = await context.Model.Complete(new ModelRequest(turns, prompt), cancellationToken);

        if (result.IsSuccess)
        {
            // Remembered so the next turn has it — the platform keeps nothing between requests.
            _memory.Remember(context.BotId, message.Chat.Id, new ModelTurn(ModelTurnRole.Assistant, result.Value.Text));

            var reply = result.Value.AnswerBounded
                ? result.Value.Text + "\n\n(Cut short — this bot's answer limit was reached.)"
                : result.Value.Text;

            await context.Client.SendMessage(message.Chat.Id, reply, cancellationToken: cancellationToken);

            return;
        }

        // The failed turn is dropped so a user retrying does not accumulate unanswered messages in a history
        // that will be sent again with the next attempt.
        _memory.Forget(context.BotId, message.Chat.Id);

        await context.Client.SendMessage(
            message.Chat.Id, Explain(result.Errors[0]), cancellationToken: cancellationToken);
    }

    /// <summary>
    /// A human reply for every failure category — never silence, and never a provider's error text.
    /// <para>
    /// Each one says what happened in the user's terms and, where the user can do something, what that is.
    /// A user who is told nothing assumes the bot is broken and keeps messaging it, which turns one failure
    /// into a stream of them; a user shown a raw provider error learns something about the operator's
    /// account rather than about their own message.
    /// </para>
    /// </summary>
    private static string Explain(IError error) => error switch
    {
        NotConfiguredError => "I'm not set up to answer yet — my operator still needs to configure my model.",

        InvalidCredentialError => "I can't reach my model right now: my operator needs to check my API key.",

        UnknownModelError => "I can't reach my model right now: the model I'm configured with isn't available.",

        // Named separately because the two are different situations for the user: a platform limit is the
        // operator's dial and will clear on its own, so "try shortly" is honest advice in both cases.
        RateLimitedError { Ceiling: not null } => "I'm handling a lot right now — please try again in a minute.",
        RateLimitedError => "My model is busy right now — please try again in a minute.",

        TemporarilyUnavailableError => "My model is temporarily unreachable. Please try again shortly.",

        TimedOutError => "That took too long to answer. Please try again, or ask something shorter.",

        RefusedError => "I'm not able to answer that one. Try rephrasing, or ask me something else.",

        // The only category the user can act on directly, so it is the one that most needs to say how.
        InputTooLongError { Source: not null } => "My instructions are too long for me to work with — my "
            + "operator needs to shorten them.",
        InputTooLongError => "That was too long for me to read. Try a shorter message, or send /reset to "
            + "clear our history.",

        UnsupportedResponseError => "I got an answer I couldn't read. Please try asking again.",

        _ => "Something went wrong answering that. Please try again."
    };
}