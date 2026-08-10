namespace TelegramBotPlatform.Public.Models;

/// <summary>
/// Everything a behavior controls about one completion. The bot's model, generation settings, credential
/// and limits are the platform's — resolved from the bot the update arrived for — and are deliberately not
/// on this record.
/// </summary>
/// <param name="Turns">The conversation to answer, chronological, oldest first.</param>
/// <param name="SystemPrompt">
/// This behavior's system instruction for this request, or null for none. It is supplied per request rather
/// than declared once, so it can depend on the update being handled.
/// <para>
/// This is the one field the platform may discard. When the bot's operator has configured a system prompt,
/// theirs is used and this one is dropped in full — never merged, never appended, never ordered against it.
/// The behavior is not told and cannot tell: being told would only invite re-injecting the instruction as a
/// conversation turn, which is the weaker position the dedicated field exists to move authors out of.
/// </para>
/// </param>
public sealed record ModelRequest(IReadOnlyList<ModelTurn> Turns, string? SystemPrompt = null);