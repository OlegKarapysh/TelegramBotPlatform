namespace TelegramBotPlatform.Public.Data;

/// <summary>
/// The statements inside one all-or-nothing unit. Handed to the callback of
/// <see cref="IBotData.InTransaction{T}"/> and valid only for its duration — the platform commits or rolls
/// back when the callback returns, and releases the transaction with the update either way.
/// <para>
/// Deliberately not <see cref="IBotData"/> itself: nesting a unit inside a unit, or starting one after the
/// outer transaction has been decided, are both mistakes this shape makes unrepresentable.
/// </para>
/// </summary>
public interface IBotDataUnit
{
    Task<Result<DataRows>> Query(
        string statement,
        IReadOnlyDictionary<string, object?> values,
        CancellationToken cancellationToken);

    Task<Result<int>> Execute(
        string statement,
        IReadOnlyDictionary<string, object?> values,
        CancellationToken cancellationToken);
}