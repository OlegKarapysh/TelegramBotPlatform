using System.Collections;

namespace TelegramBotPlatform.Public.Data;

/// <summary>
/// The rows a statement produced, <b>fully materialised</b> — never a live reader.
/// <para>
/// That is the point rather than an implementation choice: a behavior handed a lazy reader could hold the
/// connection open past the end of its update, or abandon an enumeration half way and leave one leaked. The
/// platform reads the result to the end (or fails on the row budget trying), releases the reader, and hands
/// back something inert.
/// </para>
/// </summary>
public sealed class DataRows(IReadOnlyList<string> columns, IReadOnlyList<DataRow> rows) : IReadOnlyList<DataRow>
{
    public static DataRows Empty { get; } = new([], []);

    /// <summary>The result's column names, in order.</summary>
    public IReadOnlyList<string> Columns => columns;

    public int Count => rows.Count;

    public DataRow this[int index] => rows[index];

    public IEnumerator<DataRow> GetEnumerator() => rows.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}