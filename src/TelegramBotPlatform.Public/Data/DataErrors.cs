namespace TelegramBotPlatform.Public.Data;

/// <summary>
/// The kinds of failure the storage seam distinguishes, as types rather than message text.
/// <para>
/// Three consumers act on the category rather than merely reporting it — a behavior choosing what to tell its
/// user, the admin API choosing a status code, and the platform deciding whether the failure says anything
/// about the bot's health. A reworded message, or a second engine phrasing things its own way, would silently
/// change all three.
/// </para>
/// <para>
/// <b>The health split is the one that would break quietly.</b> A behavior that <em>handles</em> a storage
/// failure returns normally, so an unconditional success would clear a durable <c>Failing</c> flag on every
/// update of a total outage. Three outcomes instead: a counted failure marks the bot; a refusal the bot
/// brought on itself by asking for something it is not allowed marks <em>neither</em>, because it has
/// neither served nor failed; anything else is a success. Each type below says which it is.
/// </para>
/// </summary>
public abstract class DataError(string message) : Error(message);

/// <summary>
/// The behavior ships no storage scripts, so it has no store and never will. A configuration fault rather
/// than an outage: nothing about the statement would make it succeed. <b>Does not count</b> toward health.
/// </summary>
public sealed class StoreNotConfiguredError(string message) : DataError(message);

/// <summary>
/// The statement was rejected or failed on its own terms — syntax, a constraint, a type mismatch, a missing
/// table. The behavior's fault far more often than the platform's, but indistinguishable from here, and a
/// bot whose every statement fails is not serving. <b>Counts</b> toward health.
/// <para>
/// The message never carries the statement text or any value bound to it (FR-032); it carries what the
/// engine said about the shape of the problem.
/// </para>
/// </summary>
public sealed class StatementFailedError(string message) : DataError(message);

/// <summary>
/// The statement's time budget elapsed and it was abandoned. <b>Counts</b> toward health — a store too slow
/// to answer is a store the bot cannot serve from.
/// </summary>
public sealed class StatementTimedOutError(string message) : DataError(message);

/// <summary>
/// The database could not be reached. Transient, and nothing to do with what was asked. <b>Counts</b> toward
/// health.
/// <para>
/// <b>Named the long way deliberately — do not shorten it to <c>StoreUnavailableError</c>.</b> That name is
/// already taken in this assembly by <c>Public.Behaviors.ExtensionErrors</c>, where it means the
/// <em>extension package</em> store is unreachable. Both namespaces are globally imported across
/// Application, Infrastructure and the integration tests, so two types with one name is not a style question:
/// it is <c>CS0104</c> at every existing unqualified use, including <c>BehaviorExtensionService</c>'s retry
/// predicate.
/// </para>
/// </summary>
public sealed class DataStoreUnavailableError(string message) : DataError(message);

/// <summary>
/// The statement would have returned more rows than the bot's result budget allows. Enforced <em>while</em>
/// reading, so an oversized result never sits in the host's memory in full. <b>Does not count</b> toward
/// health: the platform refused it, and the bot is fine.
/// </summary>
public sealed class ResultTooLargeError(string message, int limit) : DataError(message)
{
    /// <summary>The row budget that was exceeded.</summary>
    public int Limit { get; } = limit;
}

/// <summary>
/// The store is over its size limit, so writes are refused. <b>Reads continue to work</b>, so the bot can
/// still answer — a bot that has stored too much is not a bot that should go silent. <b>Does not count</b>
/// toward health.
/// <para>
/// Compared against a periodically refreshed measurement rather than one taken per write, so
/// <see cref="Bytes"/> is as of the last sweep and the store may be a little over. That is accepted: this is
/// a safety bound, not a billing one, and measuring a store's size on the statement path would tax every
/// write against a limit almost none of them approach.
/// </para>
/// </summary>
public sealed class FootprintExceededError(string message, long bytes, long limit) : DataError(message)
{
    /// <summary>The store's size as of the last measurement — the same figure the admin API reports.</summary>
    public long Bytes { get; } = bytes;

    public long Limit { get; } = limit;
}

/// <summary>
/// This bot has as many storage connections open at once as it is allowed. Bounds one bot's use so it cannot
/// exhaust a pool other bots depend on. <b>Does not count</b> toward health.
/// </summary>
public sealed class ConnectionsExhaustedError(string message, int limit) : DataError(message)
{
    public int Limit { get; } = limit;
}

/// <summary>
/// A concurrent update to the same row won, and this one did not take effect. Retrying is meaningful — this
/// is the one failure here where it is. <b>Does not count</b> toward health.
/// <para>
/// Raised only from a unit (<c>InTransaction</c>), which runs at an isolation level that turns a
/// read-then-write race into a raised conflict instead of a silently lost update. <b>The platform does not
/// retry the unit for you</b>: it cannot know whether re-running the behavior's own logic is safe, so the
/// decision is the behavior's.
/// </para>
/// </summary>
public sealed class WriteConflictError(string message) : DataError(message);

/// <summary>
/// The statement tried to reach outside this bot's store — another bot's data, or the platform's own tables —
/// or to change the shape of its own store outside the script sequence. Refused by what the connection is
/// permitted to reach, not by anything read out of the statement, so it holds for any statement whatsoever.
/// <b>Does not count</b> toward health: the bot stays up, its own store stays usable, and the attempt is
/// logged so an operator can see it happened.
/// </summary>
public sealed class OutOfBoundsError(string message) : DataError(message);