using System.Globalization;

namespace TelegramBotPlatform.Public.Data;

/// <summary>
/// One row a statement produced. Values are addressable by column name and by position, and an absent value
/// is distinguishable from an empty one: the provider's null marker is normalised to <see langword="null"/>
/// on the way in, so <see cref="IsNull(string)"/> answers the question directly rather than leaving a
/// behavior to guess what an empty string meant.
/// <para>
/// Built by the platform; a behavior only reads one. Column names are matched case-insensitively, because
/// an unquoted identifier reaches the database folded and a behavior that wrote <c>userId</c> in its
/// statement should not have to know it comes back as <c>userid</c>.
/// </para>
/// </summary>
public sealed class DataRow(IReadOnlyList<string> columns, object?[] values)
{
    public int FieldCount => values.Length;

    /// <summary>The value in <paramref name="ordinal"/>, or <see langword="null"/> when absent.</summary>
    public object? this[int ordinal] => values[ordinal];

    /// <summary>The value in <paramref name="column"/>, or <see langword="null"/> when absent.</summary>
    public object? this[string column] => values[Ordinal(column)];

    public string ColumnName(int ordinal) => columns[ordinal];

    public bool IsNull(int ordinal) => values[ordinal] is null;

    public bool IsNull(string column) => values[Ordinal(column)] is null;

    /// <summary>
    /// The value as <typeparamref name="T"/>, or <see langword="default"/> when absent. Converts when the
    /// engine's type is not the one asked for — a count that arrives as <c>int</c> is readable as
    /// <c>long</c> — and throws <see cref="InvalidCastException"/> when it genuinely cannot.
    /// </summary>
    public T? Get<T>(string column) => Convert<T>(values[Ordinal(column)], column);

    public T? Get<T>(int ordinal) => Convert<T>(values[ordinal], ColumnName(ordinal));

    /// <summary>
    /// A name that is not in the result is a <b>programmer error in the behavior</b>, not an expected
    /// failure, so it throws rather than joining the <see cref="DataError"/> family — the platform's
    /// convention reserves <c>throw</c> for exactly that.
    /// </summary>
    private int Ordinal(string column)
    {
        for (var index = 0; index < columns.Count; index++)
        {
            if (string.Equals(columns[index], column, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        throw new ArgumentOutOfRangeException(
            nameof(column),
            column,
            $"The result has no column \"{column}\". It has: {string.Join(", ", columns)}.");
    }

    private static T? Convert<T>(object? value, string column)
    {
        if (value is null)
        {
            return default;
        }

        if (value is T typed)
        {
            return typed;
        }

        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);

        try
        {
            return (T)System.Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is InvalidCastException or FormatException or OverflowException)
        {
            throw new InvalidCastException(
                $"Column \"{column}\" holds {value.GetType().Name}, which cannot be read as {typeof(T).Name}.",
                exception);
        }
    }
}