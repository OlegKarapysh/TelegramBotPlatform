using TelegramBotPlatform.Public.Data;

namespace TelegramBotPlatform.UnitTests;

/// <summary>
/// What a behavior can do with a row it was handed: reach a value by name and by position, tell an absent
/// value from an empty one, and be told plainly when it asked for a column that is not there.
/// </summary>
public sealed class DataRowTests
{
    [Fact]
    public void A_value_is_readable_by_name()
    {
        var row = new DataRow(["hits", "note"], [7L, "hello"]);

        var hits = row.Get<long>("hits");

        Assert.Equal(7L, hits);
    }

    [Fact]
    public void A_value_is_readable_by_position()
    {
        var row = new DataRow(["hits", "note"], [7L, "hello"]);

        var hits = row.Get<long>(0);

        Assert.Equal(7L, hits);
    }

    [Fact]
    public void A_column_name_matches_regardless_of_case()
    {
        // An unquoted identifier reaches Postgres folded to lower case and comes back that way, so a behavior
        // that wrote userId in its statement must not have to know that.
        var row = new DataRow(["userid"], [42L]);

        var value = row.Get<long>("userId");

        Assert.Equal(42L, value);
    }

    [Fact]
    public void An_absent_value_is_distinguishable_from_an_empty_one()
    {
        var row = new DataRow(["absent", "empty"], [null, string.Empty]);

        var absent = row.IsNull("absent");

        Assert.True(absent);
        Assert.False(row.IsNull("empty"));
        Assert.Equal(string.Empty, row.Get<string>("empty"));
    }

    [Fact]
    public void An_absent_value_reads_as_the_default_rather_than_throwing()
    {
        var row = new DataRow(["note"], [null]);

        var note = row.Get<string>("note");

        Assert.Null(note);
    }

    [Fact]
    public void A_value_of_a_narrower_type_converts_to_the_one_asked_for()
    {
        // SQLite hands back int for a small integer where Postgres hands back long. A behavior asking for the
        // type its column declares must not have to know which engine answered.
        var row = new DataRow(["hits"], [7]);

        var hits = row.Get<long>("hits");

        Assert.Equal(7L, hits);
    }

    [Fact]
    public void A_value_that_cannot_convert_is_an_InvalidCastException_naming_the_column()
    {
        var row = new DataRow(["note"], ["not a number"]);

        var thrown = Assert.Throws<InvalidCastException>(() => row.Get<long>("note"));

        Assert.Contains("note", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_column_throws_rather_than_returning_a_failure()
    {
        // A name that is not in the result is a mistake in the behavior's own code, not an expected failure,
        // so it is the one thing on this surface that throws instead of joining the DataError family.
        var row = new DataRow(["hits"], [1L]);

        var thrown = Assert.Throws<ArgumentOutOfRangeException>(() => row.Get<long>("nope"));

        Assert.Contains("hits", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_row_reports_its_field_count_and_column_names()
    {
        var row = new DataRow(["hits", "note"], [1L, null]);

        var count = row.FieldCount;

        Assert.Equal(2, count);
        Assert.Equal("note", row.ColumnName(1));
    }

    [Fact]
    public void An_empty_result_is_an_empty_list_rather_than_null()
    {
        var rows = DataRows.Empty;

        var count = rows.Count;

        Assert.Equal(0, count);
        Assert.Empty(rows);
    }

    [Fact]
    public void A_result_exposes_its_rows_in_order_and_its_column_names()
    {
        var columns = new[] { "n" };
        var rows = new DataRows(columns, [new DataRow(columns, [1L]), new DataRow(columns, [2L])]);

        var second = rows[1].Get<long>("n");

        Assert.Equal(2L, second);
        Assert.Equal(["n"], rows.Columns);
    }
}