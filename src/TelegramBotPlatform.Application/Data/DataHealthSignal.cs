namespace TelegramBotPlatform.Application.Data;

/// <summary>
/// What one update's storage use said about the bot's health, recorded by <see cref="BotDataService"/> and
/// read by <c>BotUpdateRouter</c> once the behavior has returned.
/// <para>
/// The same shape, and the same reason, as <c>ModelHealthSignal</c>: the seam reports failures as a
/// <c>Result</c> and a behavior is expected to handle them, so a bot whose store is entirely down still
/// returns <em>normally</em> from every update. An unconditional success in the router would clear the
/// durable <c>Failing</c> flag on every one of them, and the bot would look healthy throughout an outage.
/// </para>
/// <para>
/// <b>Scoped</b>, so one update's verdict cannot leak into another's.
/// </para>
/// </summary>
public sealed class DataHealthSignal
{
    private readonly Lock _gate = new();

    /// <summary>
    /// The strongest verdict this update's storage use produced. A counted failure is sticky: a behavior that
    /// issues two statements and has one fail has still met a failure the operator should see.
    /// </summary>
    public DataHealthOutcome Outcome { get; private set; } = DataHealthOutcome.None;

    /// <summary>
    /// Whether any statement in this update actually succeeded. Kept separately from <see cref="Outcome"/>
    /// because it settles the mixed case: a bot that read successfully and was then refused a write
    /// demonstrably worked.
    /// </summary>
    public bool Succeeded { get; private set; }

    public void RecordSuccess()
    {
        lock (_gate)
        {
            Succeeded = true;
        }
    }

    /// <summary>Records a failure by its category — the type, never the message.</summary>
    public void RecordFailure(DataError error)
    {
        var counted = DataFailureClassifier.CountsAgainstHealth(error);

        lock (_gate)
        {
            if (Outcome == DataHealthOutcome.CountedFailure)
            {
                return;
            }

            Outcome = counted ? DataHealthOutcome.CountedFailure : DataHealthOutcome.NotCounted;
        }
    }
}

/// <summary>The three states an update's storage use can leave behind, and why the middle one exists.</summary>
public enum DataHealthOutcome
{
    /// <summary>No storage failure — the update either succeeded or never touched a store.</summary>
    None,

    /// <summary>
    /// Only failures that say nothing about whether the bot can serve: a budget the platform enforced against
    /// it, or a boundary it was refused at. <b>Neither a success nor a failure</b> — a bot that asked for
    /// something it is not allowed and was correctly told no has learned the platform nothing about its
    /// health, so it neither becomes <c>Failing</c> nor clears an existing flag.
    /// </summary>
    NotCounted,

    /// <summary>The platform tried to reach the store and could not. Counts like any other bot failure.</summary>
    CountedFailure
}

/// <summary>
/// Which storage failures say the bot is unhealthy. Kept beside the signal, and expressed over the error
/// <em>types</em>, so adding a new <see cref="DataError"/> forces a decision here rather than silently
/// defaulting into one.
/// </summary>
public static class DataFailureClassifier
{
    public static bool CountsAgainstHealth(DataError error) => error switch
    {
        // The platform tried to serve and could not.
        StatementFailedError or StatementTimedOutError or DataStoreUnavailableError => true,

        // The platform refused on the bot's behalf, or the bot asked for something out of bounds. Nothing
        // here is evidence the bot cannot serve.
        StoreNotConfiguredError
            or ResultTooLargeError
            or FootprintExceededError
            or ConnectionsExhaustedError
            or WriteConflictError
            or OutOfBoundsError => false,

        _ => true
    };
}