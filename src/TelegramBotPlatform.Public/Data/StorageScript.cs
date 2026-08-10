namespace TelegramBotPlatform.Public.Data;

/// <summary>
/// One step in the ordered sequence that defines and evolves a behavior's storage. The platform runs the
/// pending ones in order and records the highest it applied, per store.
/// <para>
/// <b>Immutable once applied.</b> Changing the <paramref name="Statements"/> of a version some store has
/// already run is refused on upload, naming the script — history is not rewritten under stores that already
/// ran it. There are no down-migrations either: undoing a released change means shipping a further script
/// that reverses it.
/// </para>
/// <para>
/// Statements are <b>PostgreSQL</b>. The dialect is part of the SDK contract, not an implementation detail —
/// changing it would be a contract-version change. Note that the platform's own offline test suite runs
/// scripts on SQLite (it may not require a database server), so the shipped samples stay inside the subset
/// both engines accept; your own scripts are only ever run against Postgres.
/// </para>
/// </summary>
/// <param name="Version">1-based, strictly increasing across the sequence, with no gaps and no duplicates.</param>
/// <param name="Name">Names this script in a refusal message. Non-empty.</param>
/// <param name="Statements">The statements to run. Applied as one unit with the history row recording them.</param>
public sealed record StorageScript(int Version, string Name, string Statements);