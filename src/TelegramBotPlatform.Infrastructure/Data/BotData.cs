namespace TelegramBotPlatform.Infrastructure.Data;

/// <summary>
/// The seam a behavior actually holds. Its whole job is to supply the bot: the id comes from the scoped
/// <see cref="IBotContext"/> that the bot-scope filter set before the consumer was even constructed, so a
/// behavior never passes one and has no way to name another bot's.
/// <para>
/// Scoped, and thin on purpose — every rule lives in <see cref="BotDataService"/>, which the update's scope
/// also disposes.
/// </para>
/// </summary>
internal sealed class BotData(IBotContext botContext, BotDataService service) : IBotData
{
    public Task<Result<DataRows>> Query(
        string statement, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken) =>
        service.Query(botContext.BotId, statement, values, cancellationToken);

    public Task<Result<int>> Execute(
        string statement, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken) =>
        service.Execute(botContext.BotId, statement, values, cancellationToken);

    public Task<Result<T>> InTransaction<T>(
        Func<IBotDataUnit, Task<Result<T>>> work, CancellationToken cancellationToken) =>
        service.InTransaction(botContext.BotId, work, cancellationToken);
}