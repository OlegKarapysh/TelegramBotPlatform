namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// The storage seam as a behavior meets it: scripts run before the bot serves, a write in one update is
/// visible in the next, rows read by name and by position, an absent value distinguishable from an empty
/// one, and a group of statements that either all take effect or none do.
/// <para>
/// Everything between the behavior and the database is production code — the seam, the policy service, the
/// script sequencing, the catalog. Only the engine beneath the port is substituted, and it is a real SQL
/// engine rather than a stand-in, which is what lets these assertions mean anything.
/// </para>
/// </summary>
public sealed class DataSeamTests
{
    [Fact]
    public async Task A_write_in_one_update_is_visible_to_the_next()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "500:secret");

        await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        var replies = await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        Assert.Contains("hits=2", replies[^1]);
    }

    [Fact]
    public async Task A_row_is_readable_by_name_and_by_position()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "501:secret");

        var replies = await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        Assert.Contains("hits=1 by-position=1", replies[^1]);
    }

    [Fact]
    public async Task An_absent_value_is_distinguishable_from_an_empty_one()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "502:secret");
        var replies = await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        await bot.DeliverAndAwaitReply("note:", TestContext.Current.CancellationToken);
        var afterEmptyNote = await bot.DeliverAndAwaitReply("read-note", TestContext.Current.CancellationToken);

        // The note column was NULL on the first update and is an empty string now, and the two report
        // differently — which is the whole of FR-004's second half.
        Assert.Contains("note-absent=True", replies[^1]);
        Assert.Equal("note=", afterEmptyNote[^1]);
    }

    [Fact]
    public async Task A_statement_that_produces_no_rows_reports_how_many_it_affected()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "503:secret");

        var replies = await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        Assert.Contains("affected=1", replies[^1]);
    }

    [Fact]
    public async Task A_failing_unit_leaves_none_of_its_statements_visible()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "504:secret");

        var unit = await bot.DeliverAndAwaitReply("unit", TestContext.Current.CancellationToken);
        var after = await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        // The unit inserted hits=99 and then failed. If the rollback did not happen, the count below would
        // read 100 rather than starting again at 1.
        Assert.StartsWith("unit-failed:", unit[^1]);
        Assert.Contains("hits=1", after[^1]);
    }

    [Fact]
    public async Task User_supplied_text_round_trips_and_cannot_alter_the_statement()
    {
        await using var platform = PlatformTestHost.Start();
        var behavior = platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "505:secret");
        const string hostile = "o'brien \"quoted\"; DROP TABLE counters; -- ";

        await bot.DeliverAndAwaitReply($"note:{hostile}", TestContext.Current.CancellationToken);
        var readBack = await bot.DeliverAndAwaitReply("read-note", TestContext.Current.CancellationToken);

        // Stored and returned byte for byte, and the table the "statement" tried to drop is still there —
        // which it would not be if the value had reached the database as anything but data.
        Assert.Equal($"note={hostile}", readBack[^1]);
        Assert.Empty(behavior.Failures);
    }

    [Fact]
    public async Task A_behavior_that_ships_no_scripts_runs_unchanged_and_is_never_given_a_store()
    {
        await using var platform = PlatformTestHost.Start();
        var bot = await platform.RegisterBot("echo", "echo", "506:secret");

        var replies = await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);

        IReadOnlyList<BotStoreRecord> stores = [];
        await platform.InScope(async services =>
            stores = await services.GetRequiredService<IBotStoreCatalog>().List(TestContext.Current.CancellationToken));

        Assert.Contains("hello", replies[^1]);
        Assert.Empty(stores);
    }

    [Fact]
    public async Task A_bot_whose_behavior_has_no_storage_is_told_so_rather_than_failing_obscurely()
    {
        await using var platform = PlatformTestHost.Start();
        var behavior = platform.RegisterBehavior(new CountingBehavior("test-counter-scriptless") { StorageScripts = [] });
        var bot = await platform.RegisterBot("counter", behavior.Key, "507:secret");

        var replies = await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        Assert.Equal($"failed: {nameof(StoreNotConfiguredError)}", replies[^1]);
    }

    [Fact]
    public async Task A_value_written_before_a_restart_is_readable_after_it()
    {
        var database = new PlatformDatabase();
        await using var stores = new SqliteBotStoreProvider();
        long botId;

        await using (var before = Start(database, stores))
        {
            before.RegisterBehavior(new CountingBehavior());
            var bot = await before.RegisterBot("counter", CountingBehavior.DefaultKey, "508:secret");
            await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
            await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
            botId = bot.Id;
        }

        await using var after = Start(database, stores);
        after.RegisterBehavior(new CountingBehavior());
        var replies = await (await after.Bot(botId))
            .DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        // Third message overall, first in this process: the count continues rather than starting again, so the
        // store was reattached and its rows were still there. Nothing was carried over in memory — this is a
        // second host, against the same database and the same engine, exactly as a redeployed task is.
        Assert.Contains("hits=3", replies[^1]);
    }

    [Fact]
    public async Task An_uploaded_extension_persists_through_the_seam_it_only_knows_from_the_sdk()
    {
        await using var platform = PlatformTestHost.Start();
        await platform.Admin.UploadBehaviorOk(DataSamplePlugin.FileName, DataSamplePlugin.Bytes);
        var bot = await platform.RegisterBot("counter", DataSamplePlugin.BehaviorKey, "509:secret");

        await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);
        var replies = await bot.DeliverAndAwaitReply("hello again", TestContext.Current.CancellationToken);

        // The whole extension path: the host read StorageScripts off a type loaded in a collectible
        // AssemblyLoadContext, ran them, and handed a Result<DataRows> back across that boundary. An in-process
        // behavior proves none of that, because nothing has to unify.
        Assert.Equal("That's 2 message(s) from you.", replies[^1]);
    }

    private static PlatformTestHost Start(PlatformDatabase database, SqliteBotStoreProvider stores) =>
        PlatformTestHost.Start(new PlatformTestSettings { Database = database, Stores = stores });
}