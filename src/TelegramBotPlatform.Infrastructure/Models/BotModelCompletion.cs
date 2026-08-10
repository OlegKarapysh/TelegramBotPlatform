namespace TelegramBotPlatform.Infrastructure.Models;

/// <summary>
/// The model seam as one behavior sees it, bound to the bot whose update is being handled.
/// <para>
/// Scoped, and that is the whole point: <see cref="IBotContext"/> is populated by the bot-scope consume
/// filter before the consumer is constructed, so a completion always resolves the configuration and
/// credential of the bot the update arrived for. A behavior cannot name another bot, because there is
/// nowhere on <see cref="ModelRequest"/> to put one.
/// </para>
/// </summary>
public sealed class BotModelCompletion(IBotContext botContext, ModelCompletionService completions) : IModelCompletion
{
    public Task<Result<ModelAnswer>> Complete(ModelRequest request, CancellationToken cancellationToken) =>
        completions.Complete(botContext.BotId, request, cancellationToken);
}