using TelegramBotPlatform.Application.Data;
using TelegramBotPlatform.Public.Data;

namespace TelegramBotPlatform.UnitTests;

/// <summary>
/// The three structural rules a behavior's scripts must satisfy before the platform will make it available:
/// versions run from 1 with no gaps and no duplicates, and every script has a name and something to run.
/// <para>
/// The gap rule is the load-bearing one. Every comparison the migrator makes rests on "the highest version
/// applied" meaning "everything up to here has run", and a gap breaks that equivalence.
/// </para>
/// </summary>
public sealed class ScriptSequenceTests
{
    [Fact]
    public void No_scripts_is_a_valid_sequence()
    {
        var validated = ScriptSequence.Validate([]);

        Assert.True(validated.IsSuccess);
        Assert.Empty(validated.Value);
    }

    [Fact]
    public void A_sequence_from_one_with_no_gaps_is_valid()
    {
        var scripts = new StorageScript[] { new(1, "first", "SELECT 1;"), new(2, "second", "SELECT 2;") };

        var validated = ScriptSequence.Validate(scripts);

        Assert.True(validated.IsSuccess);
        Assert.Equal([1, 2], validated.Value.Select(script => script.Version));
    }

    [Fact]
    public void A_sequence_supplied_out_of_order_comes_back_in_order()
    {
        var scripts = new StorageScript[] { new(2, "second", "SELECT 2;"), new(1, "first", "SELECT 1;") };

        var validated = ScriptSequence.Validate(scripts);

        Assert.True(validated.IsSuccess);
        Assert.Equal([1, 2], validated.Value.Select(script => script.Version));
    }

    [Fact]
    public void A_sequence_that_does_not_start_at_one_is_refused()
    {
        var scripts = new StorageScript[] { new(2, "second", "SELECT 2;") };

        var validated = ScriptSequence.Validate(scripts);

        Assert.True(validated.IsFailed);
        Assert.IsType<InvalidScriptSequenceError>(validated.Errors[0]);
    }

    [Fact]
    public void A_gap_is_refused_naming_the_version_that_was_expected()
    {
        var scripts = new StorageScript[] { new(1, "first", "SELECT 1;"), new(3, "third", "SELECT 3;") };

        var validated = ScriptSequence.Validate(scripts);

        Assert.True(validated.IsFailed);
        Assert.Contains("expected 2", validated.Errors[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_duplicate_version_is_refused_and_reported_as_a_duplicate()
    {
        var scripts = new StorageScript[] { new(1, "first", "SELECT 1;"), new(1, "again", "SELECT 2;") };

        var validated = ScriptSequence.Validate(scripts);

        Assert.True(validated.IsFailed);
        Assert.Contains("more than once", validated.Errors[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_script_with_no_name_is_refused()
    {
        var scripts = new StorageScript[] { new(1, "  ", "SELECT 1;") };

        var validated = ScriptSequence.Validate(scripts);

        Assert.True(validated.IsFailed);
        Assert.Contains("no name", validated.Errors[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_script_with_no_statements_is_refused_naming_it()
    {
        var scripts = new StorageScript[] { new(1, "empty-one", "   ") };

        var validated = ScriptSequence.Validate(scripts);

        Assert.True(validated.IsFailed);
        Assert.Contains("empty-one", validated.Errors[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_checksum_is_over_the_statements_alone()
    {
        // Version and name identical, statements changed — which is exactly the shape of the rewrite the
        // migrator has to catch, and it would be invisible to a fingerprint that included the name.
        var original = new StorageScript(1, "create", "CREATE TABLE a (x INT);");
        var rewritten = new StorageScript(1, "create", "CREATE TABLE a (x TEXT);");

        var differs = ScriptSequence.Checksum(original) != ScriptSequence.Checksum(rewritten);

        Assert.True(differs);
    }

    [Fact]
    public void A_checksum_is_stable_for_the_same_statements()
    {
        var script = new StorageScript(1, "create", "CREATE TABLE a (x INT);");

        var twice = ScriptSequence.Checksum(script) == ScriptSequence.Checksum(script with { Name = "renamed" });

        // Renaming a script does not make it a different script: the operator's own label is not part of what
        // was applied, so a rename must not be refused as a rewrite.
        Assert.True(twice);
    }
}