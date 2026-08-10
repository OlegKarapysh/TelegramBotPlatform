namespace TelegramBotPlatform.Application.Models;

/// <summary>
/// What one update's model use said about the bot's health, recorded by <see cref="ModelCompletionService"/>
/// and read by <c>BotUpdateRouter</c> once the behavior has returned.
/// <para>
/// <b>Why the signal is not simply the seam calling <c>BotHealthTracker</c>.</b> The seam reports failures as
/// a <c>Result</c> rather than an exception, and a behavior is required to handle them gracefully — so a bot
/// whose model is entirely down still returns <em>normally</em> from every update. The router's existing
/// success path would then clear the durable <c>Failing</c> flag on every single one, and the bot would look
/// healthy throughout an outage. Routing the verdict through the update's own scope keeps every health write
/// in the router, where they already all are, and makes the three-state distinction expressible.
/// </para>
/// <para>
/// <b>Scoped</b>, like <c>BotHealthTracker</c> and for the same reason: every update is consumed in its own DI
/// scope, so one update's signal cannot leak into another's.
/// </para>
/// </summary>
public sealed class ModelHealthSignal
{
    private readonly Lock _gate = new();

    /// <summary>
    /// The strongest verdict this update's model use produced. A counted failure is sticky: a behavior that
    /// asks twice and is refused once has still met a failure the operator should see.
    /// </summary>
    public ModelHealthOutcome Outcome { get; private set; } = ModelHealthOutcome.None;

    /// <summary>
    /// Whether any completion in this update actually succeeded. Kept separately from
    /// <see cref="Outcome"/> because it settles the mixed case: a bot that got one answer and one refusal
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

    /// <summary>Records a failure under the FR-030 classification — the categories, never the message.</summary>
    public void RecordFailure(ModelError error)
    {
        var counted = ModelFailureClassifier.CountsAgainstHealth(error);

        lock (_gate)
        {
            if (Outcome == ModelHealthOutcome.CountedFailure)
            {
                return;
            }

            Outcome = counted ? ModelHealthOutcome.CountedFailure : ModelHealthOutcome.NotCounted;
        }
    }
}

/// <summary>
/// The three states an update's model use can leave behind, and the reason the middle one exists.
/// </summary>
public enum ModelHealthOutcome
{
    /// <summary>No model failure — the update either succeeded or never reached for a model at all.</summary>
    None,

    /// <summary>
    /// Only failures that say nothing about the bot's health: a platform-issued rate limit, a refusal, an
    /// over-long submission. <b>Neither a success nor a failure</b> — a bot whose only traffic is its own
    /// limit refusing it neither becomes <c>Failing</c> nor clears an existing <c>Failing</c>, because
    /// nothing was learned about whether it can serve.
    /// </summary>
    NotCounted,

    /// <summary>The platform tried to obtain an answer and could not. Counts like any other bot failure.</summary>
    CountedFailure
}