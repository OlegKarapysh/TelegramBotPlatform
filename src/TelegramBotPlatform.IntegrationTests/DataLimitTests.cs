namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// The budgets that stop one bot's storage use consuming the host: a statement's deadline, the result-size cap,
/// and the stored-footprint ceiling.
/// <para>
/// Each is asserted through a bot's own reply, because what the behavior is <em>told</em> is the contract — a
/// budget the platform enforced silently would be indistinguishable from one it did not enforce at all.
/// </para>
/// </summary>
public sealed class DataLimitTests
{
    [Fact]
    public async Task A_statement_that_hangs_is_abandoned_within_its_budget_and_reported_as_a_timeout()
    {
        await using var platform = PlatformTestHost.Start(
            new PlatformTestSettings { StatementTimeout = TimeSpan.FromMilliseconds(200) });
        var behavior = platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "590:secret");
        platform.Stores.Faults.HangStatements = true;

        var replies = await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        // The update ends with a reply rather than hanging: the behavior was told the statement timed out, which
        // is the whole difference between a bounded seam and a blocked bot.
        Assert.Equal($"failed: {nameof(StatementTimedOutError)}", replies[^1]);
        Assert.IsType<StatementTimedOutError>(behavior.Failures[^1]);
    }

    [Fact]
    public async Task A_bot_recovers_immediately_once_its_statements_stop_hanging()
    {
        await using var platform = PlatformTestHost.Start(
            new PlatformTestSettings { StatementTimeout = TimeSpan.FromMilliseconds(200) });
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "591:secret");
        platform.Stores.Faults.HangStatements = true;
        await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        platform.Stores.Faults.HangStatements = false;
        var replies = await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        // The abandoned statement left nothing held — no connection, no open transaction — so the next update is
        // served normally rather than queueing behind whatever the first one was waiting on.
        Assert.Contains("hits=1", replies[^1]);
    }

    [Fact]
    public async Task A_result_larger_than_the_budget_fails_rather_than_being_materialised()
    {
        await using var platform = PlatformTestHost.Start(new PlatformTestSettings { MaxRows = 10 });
        var behavior = platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "592:secret");

        var replies = await bot.DeliverAndAwaitReply("rows", TestContext.Current.CancellationToken);

        // The statement asks for 5,000 rows against a cap of 10. Enforced WHILE reading, so the host never holds
        // the oversized result — which a check after materialising would not give.
        Assert.Equal($"failed: {nameof(ResultTooLargeError)}", replies[^1]);
        Assert.IsType<ResultTooLargeError>(behavior.Failures[^1]);
    }

    [Fact]
    public async Task A_result_inside_the_budget_still_comes_back_whole()
    {
        await using var platform = PlatformTestHost.Start(new PlatformTestSettings { MaxRows = 5000 });
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "593:secret");

        var replies = await bot.DeliverAndAwaitReply("rows", TestContext.Current.CancellationToken);

        // Guards the test above: the cap is what refuses, not the statement being impossible.
        Assert.Equal("rows=5000", replies[^1]);
    }

    [Fact]
    public async Task A_store_over_its_footprint_refuses_writes_while_reads_still_succeed()
    {
        await using var platform = PlatformTestHost.Start();
        var behavior = platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "594:secret");
        await bot.DeliverAndAwaitReply("note:still-readable", TestContext.Current.CancellationToken);
        await RecordFootprint(platform, bot.Id, bytes: 512L * 1024 * 1024);

        var write = await bot.DeliverAndAwaitReply("note:refused", TestContext.Current.CancellationToken);
        var read = await bot.DeliverAndAwaitReply("read-note", TestContext.Current.CancellationToken);

        // Writes refused as a distinguishable failure, reads untouched — so the bot can still answer its users
        // while the operator deals with the size. And the earlier value is what comes back, proving the refused
        // write really did not land.
        Assert.Equal($"failed: {nameof(FootprintExceededError)}", write[^1]);
        Assert.Equal("note=still-readable", read[^1]);
        Assert.IsType<FootprintExceededError>(behavior.Failures[^1]);
    }

    [Fact]
    public async Task A_footprint_refusal_does_not_make_the_bot_failing()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "595:secret");
        await RecordFootprint(platform, bot.Id, bytes: 512L * 1024 * 1024);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            await bot.DeliverAndAwaitReply("note:refused", TestContext.Current.CancellationToken);
        }

        // A bot correctly refused a write it is not allowed to make has neither served nor failed. Counting this
        // would turn a cost control into a false outage signal.
        Assert.Equal(nameof(BotStatus.Active), (await bot.Current()).Status);
    }

    [Fact]
    public async Task A_store_that_grows_past_its_limit_refuses_writes_within_one_measurement_interval()
    {
        await using var platform = PlatformTestHost.Start(new PlatformTestSettings
        {
            // The validated floor, so the sweep has a real megabyte to find.
            MaxStoreBytes = 1024 * 1024,
            FootprintInterval = TimeSpan.FromMilliseconds(100),
            StatementTimeout = TimeSpan.FromSeconds(10)
        });
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "596:secret");

        await bot.DeliverAndAwaitReply("fill:400", TestContext.Current.CancellationToken);
        await Wait.Until(
            async () => (await bot.DeliverAndAwaitReply("note:x", TestContext.Current.CancellationToken))[^1]
                == $"failed: {nameof(FootprintExceededError)}",
            () => "the footprint sweep to notice the store had passed its limit",
            TestContext.Current.CancellationToken);

        // SC-013 end to end and through production code only: the real sweep measured a real SQLite database and
        // the real gate refused the next write. Overshoot is bounded by one interval, which is the trade the
        // clarified answer accepted rather than taxing every write with a scan.
        var store = await platform.Admin.StoreFor(bot.Id);
        Assert.NotNull(store?.Bytes);
        Assert.True(store.Bytes > 1024 * 1024, $"expected the swept footprint to exceed 1 MiB, got {store.Bytes}.");
    }

    /// <summary>
    /// Writes a measurement into the catalog — the same row the sweep writes and the same one the gate reads.
    /// Used where the point is what the gate does with a measurement, not how the measurement was taken.
    /// </summary>
    private static async Task RecordFootprint(PlatformTestHost platform, long botId, long bytes) =>
        await platform.InScope(async services =>
        {
            var catalog = services.GetRequiredService<IBotStoreCatalog>();
            var store = await catalog.ForBot(botId, TestContext.Current.CancellationToken);
            Assert.NotNull(store);

            await catalog.SetFootprint(store.Id, bytes, DateTime.UtcNow, TestContext.Current.CancellationToken);
        });
}