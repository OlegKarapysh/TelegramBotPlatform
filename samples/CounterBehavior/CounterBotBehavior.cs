using Telegram.Bot;
using TelegramBotPlatform.Public.Behaviors;
using TelegramBotPlatform.Public.Data;

namespace CounterBehavior;

/// <summary>
/// A sample behavior extension demonstrating the storage seam: it remembers how many messages each user has
/// sent it and replies with the running count. Build this project, then upload the resulting
/// <c>CounterBehavior.dll</c> via <c>POST /admin/behaviors</c> and register a bot with
/// <c>behaviorKey: "counter"</c> — the bot's store is created for it, at this behavior's current version,
/// before the bot serves its first update.
/// <para>
/// Note what is <b>not</b> here, because it is the whole point of the seam: no connection string, no
/// credential, no host or database name, no driver package, and no table-creation step at runtime. The
/// package references <c>TelegramBotPlatform.Public</c> and nothing else. Two bots running this behavior each
/// get their own store and cannot read each other's rows.
/// </para>
/// <para>
/// The dialect is <b>PostgreSQL</b> and that is part of the SDK contract. The statements below deliberately
/// stay inside the subset SQLite also accepts, because the platform's own offline test suite runs sample
/// scripts on SQLite; a behavior of your own is free to use anything PostgreSQL offers.
/// </para>
/// </summary>
public sealed class CounterBotBehavior : IBotBehavior
{
    public string Key => "counter";

    public string DisplayName => "Per-user counter";

    public string ContractVersion => BehaviorContractVersion.Current;

    /// <summary>
    /// The ordered, versioned scripts that define this behavior's data. The platform runs them in order for
    /// every bot assigned to this behavior, records the highest version applied per store, and runs only the
    /// unapplied tail when a later build adds to the sequence.
    /// <para>
    /// Two rules to ship by: versions run from 1 with no gaps, and <b>a released script is never edited</b>.
    /// Changing one the platform has already applied somewhere is refused on upload, by design — evolve the
    /// shape by adding version 2, never by rewriting version 1.
    /// </para>
    /// </summary>
    public IReadOnlyList<StorageScript> StorageScripts =>
    [
        new(1, "create-counters", """
            CREATE TABLE IF NOT EXISTS counters (
                user_id BIGINT PRIMARY KEY,
                hits    BIGINT NOT NULL DEFAULT 0
            );
            """)
    ];

    public async Task HandleUpdate(IBotUpdateContext context, CancellationToken cancellationToken)
    {
        var message = context.Update.Message;
        if (message?.From is not { } user)
        {
            return;
        }

        var reply = await Count(context, user.Id, cancellationToken);

        await context.Client.SendMessage(message.Chat.Id, reply, cancellationToken: cancellationToken);
    }

    private static async Task<string> Count(
        IBotUpdateContext context, long userId, CancellationToken cancellationToken)
    {
        // The user id travels as a VALUE, never spliced into the text. That is the only way this surface lets
        // you pass one, which is what makes "text from a Telegram message cannot change what a statement does"
        // a property of the SDK rather than of how carefully it is called.
        var bumped = await context.Data.Execute(
            """
            INSERT INTO counters (user_id, hits) VALUES (@userId, 1)
            ON CONFLICT (user_id) DO UPDATE SET hits = counters.hits + 1;
            """,
            new Dictionary<string, object?> { ["userId"] = userId },
            cancellationToken);

        // Storage failures arrive as a Result, not an exception, and a behavior is expected to answer its user
        // anyway. Returning normally here is also what keeps the bot's health honest — the platform has already
        // classified this failure and decided whether it counts.
        if (bumped.IsFailed)
        {
            return "Sorry — I couldn't count that one.";
        }

        var read = await context.Data.Query(
            "SELECT hits FROM counters WHERE user_id = @userId;",
            new Dictionary<string, object?> { ["userId"] = userId },
            cancellationToken);

        if (read.IsFailed || read.Value.Count == 0)
        {
            return "Sorry — I couldn't read your count back.";
        }

        return $"That's {read.Value[0].Get<long>("hits")} message(s) from you.";
    }
}