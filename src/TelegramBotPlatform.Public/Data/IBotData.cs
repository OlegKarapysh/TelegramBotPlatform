namespace TelegramBotPlatform.Public.Data;

/// <summary>
/// Relational storage for the bot whose update is being handled. The behavior contributes the statements it
/// issues and the values it passes; the platform contributes the database, the connection, the credential,
/// the isolation boundary, the schema lifecycle, the limits and the failure containment.
/// <para>
/// Reached from <c>IBotUpdateContext.Data</c>, so a statement always runs against the store of the bot the
/// update arrived for. A behavior cannot name another bot's store, cannot supply or read a connection string
/// or credential, and cannot choose a database.
/// </para>
/// <para>
/// <b>Values travel separately from statement text, and there is no overload that would let them not.</b>
/// No statement-only method, no interpolated-string handler, no builder — text taken from a Telegram message
/// is always data, and that is a property of what this surface omits rather than of how carefully it is
/// called.
/// </para>
/// <para>
/// Every expected failure is a <see cref="DataError"/> carried on the result; the seam does not throw for
/// them. The one exception is <see cref="OperationCanceledException"/>, which propagates when the update
/// itself is cancelled (the bot was disabled or removed, or the host is shutting down) — there is no longer
/// anyone to report a failure to.
/// </para>
/// </summary>
public interface IBotData
{
    /// <summary>
    /// Runs a statement that produces rows.
    /// </summary>
    /// <param name="statement">PostgreSQL, with named placeholders such as <c>@userId</c>.</param>
    /// <param name="values">
    /// The placeholders' values, keyed <b>without</b> the leading marker — <c>"userId"</c> for <c>@userId</c>.
    /// An unused key is ignored; a placeholder with no key fails as <see cref="StatementFailedError"/>.
    /// </param>
    Task<Result<DataRows>> Query(
        string statement,
        IReadOnlyDictionary<string, object?> values,
        CancellationToken cancellationToken);

    /// <summary>Runs a statement that does not produce rows, answering how many it affected.</summary>
    Task<Result<int>> Execute(
        string statement,
        IReadOnlyDictionary<string, object?> values,
        CancellationToken cancellationToken);

    /// <summary>
    /// Runs several statements as one unit: every one takes effect, or none does. The unit commits when
    /// <paramref name="work"/> returns success, and rolls back when it returns a failure <em>or</em> throws.
    /// <para>
    /// A unit runs at a stricter isolation level than a lone statement, so a read-then-write race raises
    /// <see cref="WriteConflictError"/> rather than silently losing one of the two writes.
    /// </para>
    /// </summary>
    Task<Result<T>> InTransaction<T>(
        Func<IBotDataUnit, Task<Result<T>>> work,
        CancellationToken cancellationToken);
}