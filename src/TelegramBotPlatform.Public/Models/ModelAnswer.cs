namespace TelegramBotPlatform.Public.Models;

/// <summary>
/// What a model answered, plus the two facts a behavior needs to present it honestly.
/// <para>
/// Deliberately more than a bare string: without <see cref="AnswerBounded"/> a behavior cannot tell a
/// truncated answer from a complete one, and would present a cut-off sentence as the model's final word.
/// </para>
/// </summary>
/// <param name="Text">The answer, already bounded to the bot's answer character limit.</param>
/// <param name="SubmissionReduced">
/// Whole oldest turns were dropped to fit the bot's context bound. No turn is ever submitted partially, and
/// the system prompt is never trimmed at all — a prompt that alone exceeds the bound fails the request
/// instead.
/// </param>
/// <param name="AnswerBounded">The returned text was truncated to the bot's answer bound.</param>
/// <param name="Usage">Tokens as the provider reported them.</param>
public sealed record ModelAnswer(string Text, bool SubmissionReduced, bool AnswerBounded, ModelUsage Usage);

/// <summary>
/// Tokens exactly as the provider reported them — zero when it reported none, never estimated, so a figure
/// reconciled against a provider invoice is only ever what the provider itself said.
/// </summary>
public sealed record ModelUsage(long InputTokens, long OutputTokens);