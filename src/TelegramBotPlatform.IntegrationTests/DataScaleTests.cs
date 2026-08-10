using System.Diagnostics;

namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// The two load claims: the platform's own operations do not degrade as stores accumulate (SC-012), and one
/// bot's storage failing does not slow another one down (SC-007).
/// <para>
/// <b>These are shape assertions, not benchmarks.</b> A test-host measurement on a shared CI machine cannot
/// pin an absolute latency, so what is asserted is the property the design turns on — that the work is a keyed
/// lookup rather than a scan, and that one bot's failure is not on another bot's path — with a generous
/// multiplier that a regression from "index" to "scan" or from "isolated" to "shared" would blow through by
/// orders of magnitude. A tight bound here would be a flaky test pretending to be a precise one.
/// </para>
/// </summary>
public sealed class DataScaleTests
{
    [Fact]
    public async Task Registering_a_bot_and_locating_a_store_do_not_degrade_as_stores_accumulate()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        await SeedStores(platform, count: 10, firstTelegramId: 20_000);

        var withTen = await TimeRegistrationAndLookup(platform, telegramBotId: 29_000);
        await SeedStores(platform, count: 990, firstTelegramId: 30_000);
        var withThousand = await TimeRegistrationAndLookup(platform, telegramBotId: 39_000);

        // The store is found by (TelegramBotId, BehaviorKey) and the listing reads only the catalog, so neither
        // touches a store — a scan over a thousand of them would not be 8x slower, it would be hundreds.
        Assert.True(
            withThousand < withTen * 8 + TimeSpan.FromMilliseconds(250),
            $"registration and lookup took {withThousand.TotalMilliseconds:0}ms with 1,000 stores present "
            + $"against {withTen.TotalMilliseconds:0}ms with 10 — the cost is supposed to be flat.");
        // The 1,000 seeded stores plus the two the timed registrations added.
        Assert.Equal(1002, (await platform.Admin.ListStores()).Count);
    }

    [Fact]
    public async Task One_bots_storage_hanging_does_not_slow_another_bot_or_the_admin_api()
    {
        await using var platform = PlatformTestHost.Start(new PlatformTestSettings
        {
            StatementTimeout = TimeSpan.FromMilliseconds(300)
        });
        platform.RegisterBehavior(new CountingBehavior());
        platform.RegisterBehavior(new CountingBehavior("healthy-counter"));
        var broken = await platform.RegisterBot("broken", CountingBehavior.DefaultKey, "40000:secret");
        var healthy = await platform.RegisterBot("healthy", "healthy-counter", "40001:secret");
        var baseline = await MedianReply(healthy, samples: 5);
        await platform.BreakOnly(broken.Id);

        platform.Stores.Faults.HangStatements = true;
        var hanging = Enumerable.Range(0, 3).Select(_ => broken.Deliver("count")).ToArray();
        var duringFailure = await MedianReply(healthy, samples: 5);
        var adminWorked = (await platform.Admin.ListBots()).Count == 2;
        await Task.WhenAll(hanging);
        platform.Stores.Faults.HangStatements = false;

        // The healthy bot's replies are unaffected while every one of the broken bot's statements is hanging out
        // its full budget, because nothing is shared between them but the engine's connection pool. The 20% of
        // SC-007 is the intent; the floor absorbs the scheduling noise a 5-sample median on a CI box carries.
        Assert.True(adminWorked, "the admin API must keep answering while a bot's storage is hanging.");
        Assert.True(
            duringFailure <= baseline * 1.2 + TimeSpan.FromMilliseconds(150),
            $"the healthy bot's median reply went from {baseline.TotalMilliseconds:0}ms to "
            + $"{duringFailure.TotalMilliseconds:0}ms while another bot's storage hung.");
        Assert.Contains(
            "hits=",
            (await healthy.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken))[^1]);
    }

    /// <summary>
    /// Registers one more bot and then reads the store listing back — the two operations SC-012 names, timed
    /// together because an operator pays for both on the path that matters.
    /// </summary>
    private static async Task<TimeSpan> TimeRegistrationAndLookup(PlatformTestHost platform, long telegramBotId)
    {
        var elapsed = Stopwatch.StartNew();

        var bot = await platform.RegisterBot($"timed-{telegramBotId}", CountingBehavior.DefaultKey, $"{telegramBotId}:secret");
        var store = await platform.Admin.StoreFor(bot.Id);

        elapsed.Stop();
        Assert.NotNull(store);

        return elapsed.Elapsed;
    }

    /// <summary>
    /// Stores created through the production migrator, which is the only way to get a real one — and the point:
    /// a thousand stores that the platform did not create would prove nothing about the platform's cost.
    /// </summary>
    private static async Task SeedStores(PlatformTestHost platform, int count, long firstTelegramId) =>
        await platform.InScope(async services =>
        {
            var migrator = services.GetRequiredService<StorageMigrator>();

            for (var index = 0; index < count; index++)
            {
                var telegramBotId = firstTelegramId + index;
                var created = await migrator.EnsureStore(
                    telegramBotId,
                    telegramBotId,
                    CountingBehavior.DefaultKey,
                    new CountingBehavior().StorageScripts,
                    TestContext.Current.CancellationToken);

                Assert.True(created.IsSuccess);
            }
        });

    private static async Task<TimeSpan> MedianReply(HostedBot bot, int samples)
    {
        var timings = new List<TimeSpan>(samples);

        for (var sample = 0; sample < samples; sample++)
        {
            var elapsed = Stopwatch.StartNew();
            await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
            timings.Add(elapsed.Elapsed);
        }

        timings.Sort();

        return timings[timings.Count / 2];
    }
}