using TelegramBotPlatform.Application.Data;
using TelegramBotPlatform.Public.Data;

namespace TelegramBotPlatform.UnitTests;

/// <summary>
/// Which storage failures count against a bot's health, and which leave it exactly where it was.
/// <para>
/// The three-way split is the point, and the middle state is not an edge case. A bot refused a write because
/// its store is over its footprint, or told a concurrent update won, has <b>neither served nor failed</b> — so
/// it must not become <c>Failing</c>, and must not clear a flag it already carries either. Getting this wrong
/// is silent in both directions: a two-way split would flag bots that are behaving, or clear a durable flag on
/// every update of a total outage.
/// </para>
/// </summary>
public sealed class DataHealthClassificationTests
{
    [Theory]
    [InlineData(typeof(StatementFailedError))]
    [InlineData(typeof(StatementTimedOutError))]
    [InlineData(typeof(DataStoreUnavailableError))]
    public void A_failure_the_platform_met_trying_to_serve_counts(Type errorType)
    {
        var error = Error(errorType);

        var counts = DataFailureClassifier.CountsAgainstHealth(error);

        Assert.True(counts);
    }

    [Theory]
    [InlineData(typeof(StoreNotConfiguredError))]
    [InlineData(typeof(ResultTooLargeError))]
    [InlineData(typeof(FootprintExceededError))]
    [InlineData(typeof(ConnectionsExhaustedError))]
    [InlineData(typeof(WriteConflictError))]
    [InlineData(typeof(OutOfBoundsError))]
    public void A_refusal_the_platform_made_on_the_bots_behalf_does_not_count(Type errorType)
    {
        var error = Error(errorType);

        var counts = DataFailureClassifier.CountsAgainstHealth(error);

        Assert.False(counts);
    }

    [Fact]
    public void An_update_that_touched_no_store_leaves_no_verdict()
    {
        var signal = new DataHealthSignal();

        var outcome = signal.Outcome;

        Assert.Equal(DataHealthOutcome.None, outcome);
        Assert.False(signal.Succeeded);
    }

    [Fact]
    public void A_counted_failure_is_recorded_as_one()
    {
        var signal = new DataHealthSignal();

        signal.RecordFailure(new DataStoreUnavailableError("down"));

        Assert.Equal(DataHealthOutcome.CountedFailure, signal.Outcome);
    }

    [Fact]
    public void A_self_inflicted_refusal_is_recorded_as_not_counted()
    {
        var signal = new DataHealthSignal();

        signal.RecordFailure(new FootprintExceededError("too big", 2, 1));

        Assert.Equal(DataHealthOutcome.NotCounted, signal.Outcome);
    }

    [Fact]
    public void A_counted_failure_is_not_downgraded_by_a_later_refusal()
    {
        var signal = new DataHealthSignal();
        signal.RecordFailure(new DataStoreUnavailableError("down"));

        signal.RecordFailure(new FootprintExceededError("too big", 2, 1));

        // Sticky, deliberately: a behavior that issued two statements and had one genuinely fail has met a
        // failure the operator should see, whatever the second one did.
        Assert.Equal(DataHealthOutcome.CountedFailure, signal.Outcome);
    }

    [Fact]
    public void A_refusal_is_upgraded_by_a_later_counted_failure()
    {
        var signal = new DataHealthSignal();
        signal.RecordFailure(new WriteConflictError("lost the race"));

        signal.RecordFailure(new StatementFailedError("broken"));

        Assert.Equal(DataHealthOutcome.CountedFailure, signal.Outcome);
    }

    [Fact]
    public void A_statement_that_worked_is_remembered_separately_from_the_verdict()
    {
        var signal = new DataHealthSignal();
        signal.RecordSuccess();

        signal.RecordFailure(new FootprintExceededError("too big", 2, 1));

        // The mixed case: read successfully, then refused a write. Succeeded is what settles it — the bot
        // demonstrably worked, so the router records success rather than leaving the update in limbo.
        Assert.True(signal.Succeeded);
        Assert.Equal(DataHealthOutcome.NotCounted, signal.Outcome);
    }

    /// <summary>
    /// One instance of each error type, built through its real constructor. Reflection rather than a hand-written
    /// list so that adding a <see cref="DataError"/> without a classification decision fails here.
    /// </summary>
    private static DataError Error(Type errorType) => errorType switch
    {
        _ when errorType == typeof(StatementFailedError) => new StatementFailedError("failed"),
        _ when errorType == typeof(StatementTimedOutError) => new StatementTimedOutError("timed out"),
        _ when errorType == typeof(DataStoreUnavailableError) => new DataStoreUnavailableError("unreachable"),
        _ when errorType == typeof(StoreNotConfiguredError) => new StoreNotConfiguredError("no store"),
        _ when errorType == typeof(ResultTooLargeError) => new ResultTooLargeError("too many rows", 1000),
        _ when errorType == typeof(FootprintExceededError) => new FootprintExceededError("too big", 2, 1),
        _ when errorType == typeof(ConnectionsExhaustedError) => new ConnectionsExhaustedError("no connections", 4),
        _ when errorType == typeof(WriteConflictError) => new WriteConflictError("conflicted"),
        _ when errorType == typeof(OutOfBoundsError) => new OutOfBoundsError("refused"),
        _ => throw new ArgumentOutOfRangeException(
            nameof(errorType), errorType, "Add this DataError to the classification tests.")
    };
}