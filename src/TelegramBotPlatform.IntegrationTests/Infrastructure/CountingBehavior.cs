using System.Globalization;

namespace TelegramBotPlatform.IntegrationTests.Infrastructure;

/// <summary>
/// A behavior that remembers something between updates — a per-user counter — and replies with it. The
/// shortest thing that exercises the storage seam end to end, so a test's payoff assertion can be a bot's
/// reply rather than an internal call.
/// <para>
/// It reaches storage only through <c>IBotUpdateContext.Data</c> and never names a connection, a credential
/// or a schema, which is the same position a real extension is in. Registered into the running catalog rather
/// than uploaded, because what is under test here is the seam and not the loader.
/// </para>
/// <para>
/// Its scripts stay inside the SQL subset both engines accept, for the reason the SDK contract documents:
/// the offline suite runs them on SQLite while the contract's dialect is PostgreSQL.
/// </para>
/// </summary>
public sealed class CountingBehavior(string key = CountingBehavior.DefaultKey) : IBotBehavior
{
    public const string DefaultKey = "test-counter";

    public string Key { get; } = key;

    public string DisplayName => $"Counter ({Key})";

    public string ContractVersion => BehaviorContractVersion.Current;

    public IReadOnlyList<StorageScript> StorageScripts { get; set; } =
    [
        new(1, "create-counters", """
            CREATE TABLE IF NOT EXISTS counters (
                user_id BIGINT PRIMARY KEY,
                hits    BIGINT NOT NULL DEFAULT 0,
                note    TEXT
            );
            """)
    ];

    /// <summary>The failures this behavior was handed, so a test can assert on the category a bot really saw.</summary>
    public IReadOnlyList<DataError> Failures
    {
        get
        {
            lock (_failures)
            {
                return _failures.ToArray();
            }
        }
    }

    private readonly List<DataError> _failures = [];

    public async Task HandleUpdate(IBotUpdateContext context, CancellationToken cancellationToken)
    {
        var message = context.Update.Message;
        if (message?.Text is not { } text || message.From is not { } user)
        {
            return;
        }

        var reply = await Handle(context, user.Id, text, cancellationToken);

        await context.Client.SendMessage(message.Chat.Id, reply, cancellationToken: cancellationToken);
    }

    private async Task<string> Handle(
        IBotUpdateContext context, long userId, string text, CancellationToken cancellationToken)
    {
        // A tiny command surface, so one behavior can drive every scenario without a test needing its own.
        if (text.StartsWith("note:", StringComparison.Ordinal))
        {
            return await Note(context, userId, text["note:".Length..], cancellationToken);
        }

        if (text.StartsWith("reach:", StringComparison.Ordinal))
        {
            return await Reach(context, text["reach:".Length..], cancellationToken);
        }

        if (text.StartsWith("fill:", StringComparison.Ordinal))
        {
            return await Fill(context, int.Parse(text["fill:".Length..], CultureInfo.InvariantCulture), cancellationToken);
        }

        return text switch
        {
            "read-note" => await ReadNote(context, userId, cancellationToken),
            "unit" => await Unit(context, userId, cancellationToken),
            "rows" => await Rows(context, cancellationToken),
            "alter" => await Alter(context, cancellationToken),
            "conflict" => await Conflict(context, userId, cancellationToken),
            _ => await Count(context, userId, cancellationToken)
        };
    }

    private async Task<string> Count(IBotUpdateContext context, long userId, CancellationToken cancellationToken)
    {
        var bumped = await context.Data.Execute(
            """
            INSERT INTO counters (user_id, hits) VALUES (@userId, 1)
            ON CONFLICT (user_id) DO UPDATE SET hits = counters.hits + 1;
            """,
            new Dictionary<string, object?> { ["userId"] = userId },
            cancellationToken);

        if (bumped.IsFailed)
        {
            return Explain(bumped.Errors[0]);
        }

        var read = await context.Data.Query(
            "SELECT hits, note FROM counters WHERE user_id = @userId;",
            new Dictionary<string, object?> { ["userId"] = userId },
            cancellationToken);

        if (read.IsFailed)
        {
            return Explain(read.Errors[0]);
        }

        var row = read.Value[0];

        // By name AND by position, and the absent/empty distinction, all in the one reply — so the assertions
        // that care about them read the bot's own words rather than reaching inside it.
        return $"hits={row.Get<long>("hits")} by-position={row.Get<long>(0)} "
               + $"note-absent={row.IsNull("note")} affected={bumped.Value}";
    }

    private async Task<string> Note(
        IBotUpdateContext context, long userId, string note, CancellationToken cancellationToken)
    {
        var written = await context.Data.Execute(
            """
            INSERT INTO counters (user_id, hits, note) VALUES (@userId, 0, @note)
            ON CONFLICT (user_id) DO UPDATE SET note = @note;
            """,
            new Dictionary<string, object?> { ["userId"] = userId, ["note"] = note },
            cancellationToken);

        return written.IsFailed ? Explain(written.Errors[0]) : $"noted affected={written.Value}";
    }

    private async Task<string> ReadNote(IBotUpdateContext context, long userId, CancellationToken cancellationToken)
    {
        var read = await context.Data.Query(
            "SELECT note FROM counters WHERE user_id = @userId;",
            new Dictionary<string, object?> { ["userId"] = userId },
            cancellationToken);

        if (read.IsFailed)
        {
            return Explain(read.Errors[0]);
        }

        return read.Value.Count == 0 ? "no-row" : $"note={read.Value[0].Get<string>("note")}";
    }

    /// <summary>Two writes that must land together, the second of which fails — so the unit has to undo the first.</summary>
    private async Task<string> Unit(IBotUpdateContext context, long userId, CancellationToken cancellationToken)
    {
        var outcome = await context.Data.InTransaction(
            async unit =>
            {
                var first = await unit.Execute(
                    "INSERT INTO counters (user_id, hits) VALUES (@userId, 99);",
                    new Dictionary<string, object?> { ["userId"] = userId },
                    cancellationToken);

                if (first.IsFailed)
                {
                    return Result.Fail<int>(first.Errors);
                }

                // Deliberately invalid: the point of the unit is that the row above must not survive it.
                return await unit.Execute(
                    "INSERT INTO no_such_table (x) VALUES (1);",
                    new Dictionary<string, object?>(),
                    cancellationToken);
            },
            cancellationToken);

        return outcome.IsFailed ? $"unit-failed: {Explain(outcome.Errors[0])}" : "unit-committed";
    }

    /// <summary>
    /// Deliberately addresses a store that is not this bot's, by name — the attempt US3 scenario 2 is about.
    /// The platform must make this fail whatever the statement says, because nothing above the connection
    /// reads the statement at all.
    /// </summary>
    private async Task<string> Reach(IBotUpdateContext context, string schemaName, CancellationToken cancellationToken)
    {
        var read = await context.Data.Query(
            $"SELECT hits FROM {schemaName}.counters;", new Dictionary<string, object?>(), cancellationToken);

        return read.IsFailed ? Explain(read.Errors[0]) : $"reached rows={read.Value.Count}";
    }

    /// <summary>Grows the store past a megabyte, so a real footprint measurement has something to measure.</summary>
    private async Task<string> Fill(IBotUpdateContext context, int rows, CancellationToken cancellationToken)
    {
        var payload = new string('x', 4096);

        for (var row = 0; row < rows; row++)
        {
            var written = await context.Data.Execute(
                """
                INSERT INTO counters (user_id, hits, note) VALUES (@userId, 0, @note)
                ON CONFLICT (user_id) DO UPDATE SET note = @note;
                """,
                new Dictionary<string, object?> { ["userId"] = 1_000_000 + row, ["note"] = payload },
                cancellationToken);

            if (written.IsFailed)
            {
                return Explain(written.Errors[0]);
            }
        }

        return $"filled rows={rows}";
    }

    /// <summary>Asks for more rows than any sane budget allows — the result cap, met while reading.</summary>
    private async Task<string> Rows(IBotUpdateContext context, CancellationToken cancellationToken)
    {
        // Generated in the database rather than inserted, so the test does not pay for a thousand round trips
        // to arrange a query that must fail before materialising anything.
        var read = await context.Data.Query(
            """
            WITH RECURSIVE many(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM many WHERE n < 5000)
            SELECT n FROM many;
            """,
            new Dictionary<string, object?>(),
            cancellationToken);

        return read.IsFailed ? Explain(read.Errors[0]) : $"rows={read.Value.Count}";
    }

    /// <summary>Tries to change its own store's shape mid-update, which the script sequence alone may do.</summary>
    private async Task<string> Alter(IBotUpdateContext context, CancellationToken cancellationToken)
    {
        var altered = await context.Data.Execute(
            "ALTER TABLE counters ADD COLUMN sneaked TEXT;", new Dictionary<string, object?>(), cancellationToken);

        return altered.IsFailed ? Explain(altered.Errors[0]) : "altered";
    }

    /// <summary>
    /// A read-then-write unit: the shape that <c>READ COMMITTED</c> would turn into a silently lost update,
    /// and that a stricter level turns into a conflict one of the two racers is told about (FR-036).
    /// </summary>
    private async Task<string> Conflict(IBotUpdateContext context, long userId, CancellationToken cancellationToken)
    {
        var outcome = await context.Data.InTransaction(
            async unit =>
            {
                var read = await unit.Query(
                    "SELECT hits FROM counters WHERE user_id = @userId;",
                    new Dictionary<string, object?> { ["userId"] = userId },
                    cancellationToken);

                if (read.IsFailed)
                {
                    return Result.Fail<int>(read.Errors);
                }

                var hits = read.Value.Count == 0 ? 0 : read.Value[0].Get<long>("hits");

                return await unit.Execute(
                    """
                    INSERT INTO counters (user_id, hits) VALUES (@userId, @hits)
                    ON CONFLICT (user_id) DO UPDATE SET hits = @hits;
                    """,
                    new Dictionary<string, object?> { ["userId"] = userId, ["hits"] = hits + 1 },
                    cancellationToken);
            },
            cancellationToken);

        return outcome.IsFailed ? $"conflict-failed: {Explain(outcome.Errors[0])}" : "conflict-committed";
    }

    private string Explain(IError error)
    {
        if (error is DataError dataError)
        {
            lock (_failures)
            {
                _failures.Add(dataError);
            }
        }

        return $"failed: {error.GetType().Name}";
    }
}