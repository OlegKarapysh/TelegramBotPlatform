namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// Drives a success and every failure path with a sentinel stored value, then hunts for it — and for the
/// platform's own connection string — in the two places neither may reach: <b>any log line at any level</b>,
/// and <b>any admin API response</b>.
/// <para>
/// FR-032 is wider than the boundary attempts FR-014 covers: <em>every</em> storage failure must name the bot
/// and the behavior without reproducing a stored value, the statement text, or the platform's credential. So
/// the sweep runs after a refusal, a timeout, an outage and an out-of-boundary attempt, not only after a
/// success — a leak that only happens on the exception path is exactly the one a happy-path scan misses.
/// </para>
/// <para>
/// This feature introduces <b>no new credential</b> — a per-store Postgres role is not a login — so what there
/// is to protect is the platform's own connection string and the bot's data. Both are swept here.
/// </para>
/// <para>
/// The host runs at <c>Trace</c>. At the default level almost nothing is written, and a scan over an empty log
/// would pass by having nothing to find, which is the failure mode a leak test most needs to avoid.
/// </para>
/// </summary>
public sealed class DataSecretLeakTests
{
    private const string SentinelValue = "SENTINEL-STORED-VALUE-MUST-NEVER-APPEAR";

    /// <summary>The host's real connection string for these tests, so a fragment of it is findable if leaked.</summary>
    private const string ConnectionFragment = "integration-tests";

    [Fact]
    public async Task A_successful_write_and_read_leaves_no_stored_value_in_any_log_line()
    {
        var logs = new CapturingLoggerProvider();
        await using var platform = StartCapturing(logs);
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "560:secret");

        var replies = await bot.DeliverAndAwaitReply($"note:{SentinelValue}", TestContext.Current.CancellationToken);

        Assert.Equal("noted affected=1", replies[^1]);
        Assert.NotEmpty(logs.Lines);
        AssertNoLeakIn(logs.Lines);
    }

    [Fact]
    public async Task Every_failure_path_leaves_no_stored_value_and_no_connection_string_in_any_log_line()
    {
        var logs = new CapturingLoggerProvider();
        await using var platform = StartCapturing(logs);
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "561:secret");
        await bot.DeliverAndAwaitReply($"note:{SentinelValue}", TestContext.Current.CancellationToken);

        await DriveEveryFailure(platform, bot);

        // Four different failure categories, all logged, none of them carrying the row that was written, the
        // statement that wrote it, or the platform's own connection string.
        Assert.NotEmpty(logs.Lines);
        AssertNoLeakIn(logs.Lines);
    }

    [Fact]
    public async Task Every_failure_path_leaves_no_stored_value_in_any_admin_response()
    {
        var logs = new CapturingLoggerProvider();
        await using var platform = StartCapturing(logs);
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "562:secret");
        await bot.DeliverAndAwaitReply($"note:{SentinelValue}", TestContext.Current.CancellationToken);
        await DriveEveryFailure(platform, bot);

        var bodies = await ReadEveryStoreFacingResponse(platform, bot.Id);

        // Guards the guard: the responses were really read and really carry content, so "no sentinel" is a
        // finding rather than an empty search.
        Assert.NotEmpty(bodies);
        Assert.Contains(bodies, body => body.Contains(CountingBehavior.DefaultKey, StringComparison.Ordinal));
        AssertNoLeakIn(bodies);
    }

    [Fact]
    public async Task The_store_listing_has_no_field_that_could_carry_a_schema_or_a_role()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "563:secret");

        var body = await (await platform.Admin.GetStores()).Content.ReadAsStringAsync(
            TestContext.Current.CancellationToken);

        // The schema and role names are how the platform addresses a store. They are not secrets, but they are
        // not the operator's business either, and there is deliberately no field on this response that carries
        // one — so the response cannot become a map of where to point a statement.
        var schemaName = await SchemaOf(platform, bot.Id);
        Assert.DoesNotContain(schemaName, body, StringComparison.Ordinal);
        Assert.DoesNotContain("schemaName", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("roleName", body, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// One update per failure category the seam can produce offline: an out-of-boundary reach, an oversized
    /// result, a hung statement, and an unreachable store.
    /// </summary>
    private static async Task DriveEveryFailure(PlatformTestHost platform, HostedBot bot)
    {
        await bot.DeliverAndAwaitReply("reach:platform.\"Bots\"", TestContext.Current.CancellationToken);
        await bot.DeliverAndAwaitReply("rows", TestContext.Current.CancellationToken);

        platform.Stores.Faults.HangStatements = true;
        await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        platform.Stores.Faults.HangStatements = false;

        platform.Stores.Faults.SessionFailure = StoreFailureKind.Unavailable;
        await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        platform.Stores.Faults.SessionFailure = null;
    }

    private static async Task<IReadOnlyList<string>> ReadEveryStoreFacingResponse(
        PlatformTestHost platform, long botId)
    {
        var responses = new List<HttpResponseMessage>
        {
            await platform.Admin.GetStores(),
            await platform.Admin.GetBot(botId),
            await platform.Admin.DestroyStore(botId)
        };

        var bodies = new List<string>();

        foreach (var response in responses)
        {
            bodies.Add(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        return bodies;
    }

    private static async Task<string> SchemaOf(PlatformTestHost platform, long botId)
    {
        var schemaName = string.Empty;

        await platform.InScope(async services =>
        {
            var store = await services.GetRequiredService<IBotStoreCatalog>()
                .ForBot(botId, TestContext.Current.CancellationToken);
            Assert.NotNull(store);
            schemaName = store.SchemaName;
        });

        return schemaName;
    }

    private static void AssertNoLeakIn(IReadOnlyList<string> lines)
    {
        var leaked = lines
            .Where(line =>
                line.Contains(SentinelValue, StringComparison.OrdinalIgnoreCase)
                || line.Contains(ConnectionFragment, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Empty(leaked);
    }

    private static PlatformTestHost StartCapturing(CapturingLoggerProvider logs) =>
        PlatformTestHost.Start(new PlatformTestSettings
        {
            LoggerProvider = logs,
            MinimumLogLevel = "Trace",
            // Short so the hung-statement path finishes inside the test rather than outliving it.
            StatementTimeout = TimeSpan.FromMilliseconds(200),
            MaxRows = 10
        });
}