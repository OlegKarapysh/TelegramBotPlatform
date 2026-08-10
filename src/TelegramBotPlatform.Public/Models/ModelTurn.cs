namespace TelegramBotPlatform.Public.Models;

/// <summary>One turn of a conversation submitted to a model.</summary>
public sealed record ModelTurn(ModelTurnRole Role, string Content);

/// <summary>
/// Who authored a turn.
/// <para>
/// There is deliberately <b>no</b> <c>System</c> member. The system prompt is a dedicated field on
/// <see cref="ModelRequest"/>, not a turn, and keeping it out of the turn vocabulary is what makes that
/// separation structural rather than a convention: an instruction cannot arrive as conversation — where an
/// end user's own turn sits beside it and could contradict it — and the platform never has to scan a turn
/// list to work out which entries were meant as instruction.
/// </para>
/// </summary>
public enum ModelTurnRole
{
    User,
    Assistant
}