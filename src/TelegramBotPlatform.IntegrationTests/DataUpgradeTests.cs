namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// A behavior's storage evolving with the behavior: every affected store reaches the new version, or none does
/// and the previous version keeps serving.
/// <para>
/// <b>How these are driven, and why.</b> The operator's trigger is <c>PUT /admin/behaviors/{packageName}</c>,
/// and exercising a genuine v1 → v2 through it would need two separately compiled sample packages. The
/// endpoint's own wiring is covered here with the real package (a replacement carrying no new scripts, which is
/// scenario 5 exactly); the atomicity scenarios are driven through the same production
/// <see cref="StorageMigrator"/> and <see cref="StoreReconciliation"/> the endpoint calls, resolved out of the
/// running host so the catalog, the engine and the one transaction are all the real ones. What is <em>not</em>
/// substituted is anything between the trigger and the database.
/// </para>
/// <para>
/// One property is Postgres-only by construction and is covered in <c>Postgres/PostgresUpgradeTests</c>: the
/// offline engine cannot make a fleet upgrade one transaction, because each store is a separate database. It
/// commits them at the end instead, which leaves a mixed-state window the shipped path does not have.
/// </para>
/// </summary>
public sealed class DataUpgradeTests
{
    [Fact]
    public async Task A_fleet_upgrade_carries_every_store_and_preserves_every_row()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior { StorageScripts = V1() });
        var bots = await RegisterFleet(platform, count: 3, firstToken: 570);
        foreach (var bot in bots)
        {
            await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        }

        var upgraded = await Upgrade(platform, V1AndV2());

        Assert.Equal(3, upgraded.Value.StoresUpgraded);
        Assert.All(await platform.Admin.ListStores(), store => Assert.Equal(2, store.Version));
        // Every existing row intact: each bot's count continues from 1 rather than starting again, and the
        // column the new script added is readable on the same row.
        foreach (var bot in bots)
        {
            var replies = await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
            Assert.Contains("hits=2", replies[^1]);
            Assert.Contains("note-absent=True", replies[^1]);
        }
    }

    [Fact]
    public async Task One_store_whose_script_fails_leaves_every_store_on_the_previous_version()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior { StorageScripts = V1() });
        await RegisterFleet(platform, count: 3, firstToken: 573);
        platform.Stores.Faults.FailScripts = true;

        var upgraded = await Upgrade(platform, V1AndV2());

        Assert.True(upgraded.IsFailed);
        Assert.All(await platform.Admin.ListStores(), store => Assert.Equal(1, store.Version));
    }

    [Fact]
    public async Task A_package_that_changed_an_applied_script_is_refused_naming_it()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior { StorageScripts = V1() });
        await RegisterFleet(platform, count: 1, firstToken: 576);

        var upgraded = await Upgrade(
            platform, [new StorageScript(1, "create-counters", "CREATE TABLE counters (user_id BIGINT);")]);

        // History is not rewritten under a store that already ran it — ship the change as a further script.
        var refusal = Assert.IsType<ScriptHistoryRewrittenError>(upgraded.Errors[0]);
        Assert.Equal("create-counters", refusal.Script);
    }

    [Fact]
    public async Task A_package_behind_an_existing_store_is_refused_as_a_downgrade()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior { StorageScripts = V1AndV2() });
        await RegisterFleet(platform, count: 1, firstToken: 577);

        var upgraded = await Upgrade(platform, V1());

        var refusal = Assert.IsType<ScriptDowngradeError>(upgraded.Errors[0]);
        Assert.Equal(1, refusal.PackageVersion);
        Assert.Equal(2, refusal.StoreVersion);
    }

    [Fact]
    public async Task A_replacement_carrying_no_new_scripts_touches_no_store()
    {
        await using var platform = PlatformTestHost.Start();
        await platform.Admin.UploadBehaviorOk(DataSamplePlugin.FileName, DataSamplePlugin.Bytes);
        var bot = await platform.RegisterBot("counter", DataSamplePlugin.BehaviorKey, "578:secret");
        await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);

        var replaced = await platform.Admin.ReplaceBehaviorOk(DataSamplePlugin.FileName, DataSamplePlugin.Bytes);

        // The real endpoint, the real loader, the real hot swap — and the storage step short-circuits before it
        // takes the lock, because every script the package ships has already been applied.
        Assert.Equal(0, replaced.StoresUpgraded);
        Assert.Equal(0, replaced.StoresCreated);
        Assert.Equal(1, replaced.Version);
        Assert.Equal([DataSamplePlugin.BehaviorKey], replaced.Loaded);
        Assert.Equal(
            "That's 2 message(s) from you.",
            (await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken))[^1]);
    }

    [Fact]
    public async Task A_multi_behavior_package_upgrades_every_behaviors_stores_or_none()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior("pack-one") { StorageScripts = V1() });
        platform.RegisterBehavior(new CountingBehavior("pack-two") { StorageScripts = V1() });
        var first = await platform.RegisterBot("one", "pack-one", "579:secret");
        var second = await platform.RegisterBot("two", "pack-two", "580:secret");
        await first.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        await second.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        var upgraded = await UpgradeMany(
            platform,
            new Dictionary<string, IReadOnlyList<StorageScript>>(StringComparer.Ordinal)
            {
                ["pack-one"] = V1AndV2(),
                ["pack-two"] = V1AndV2()
            });

        Assert.Equal(2, upgraded.Value.StoresUpgraded);
        Assert.All(await platform.Admin.ListStores(), store => Assert.Equal(2, store.Version));
    }

    [Fact]
    public async Task A_behavior_gaining_its_first_scripts_gets_stores_for_the_bots_already_on_it()
    {
        await using var platform = PlatformTestHost.Start();
        var behavior = platform.RegisterBehavior(new CountingBehavior { StorageScripts = [] });
        var bot = await platform.RegisterBot("counter", behavior.Key, "581:secret");
        var beforeStores = await platform.Admin.ListStores();

        var upgraded = await Upgrade(platform, V1());

        // Creation and upgrade are one mechanism, so a behavior can become stateful in a later version without
        // the operator re-registering the bots already on it.
        Assert.Empty(beforeStores);
        Assert.Equal(new UpgradeOutcome(StoresUpgraded: 0, StoresCreated: 1), upgraded.Value);
        Assert.Equal(1, (await platform.Admin.StoreFor(bot.Id))?.Version);
    }

    [Fact]
    public async Task A_built_ins_scripts_advancing_across_a_restart_are_reconciled_before_the_host_serves()
    {
        var database = new PlatformDatabase();
        await using var stores = new SqliteBotStoreProvider();
        long botId;

        await using (var before = Start(database, stores))
        {
            before.RegisterBehavior(new CountingBehavior { StorageScripts = V1() });
            var bot = await before.RegisterBot("counter", CountingBehavior.DefaultKey, "582:secret");
            await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
            botId = bot.Id;
        }

        await using var after = Start(database, stores);
        after.RegisterBehavior(new CountingBehavior { StorageScripts = V1AndV2() });
        var reconciled = await Reconcile(after);

        // No operator action triggers this — there is no package to replace — so the new build's own startup
        // has to do it, or the bot is stranded on v1 for good.
        Assert.Equal(1, reconciled.Value.StoresUpgraded);
        Assert.Equal(2, (await after.Admin.StoreFor(botId))?.Version);
        Assert.Contains(
            "hits=2",
            (await (await after.Bot(botId)).DeliverAndAwaitReply("count", TestContext.Current.CancellationToken))[^1]);
    }

    [Fact]
    public async Task A_reconciliation_that_cannot_complete_is_reported_as_a_failure_the_host_aborts_on()
    {
        var database = new PlatformDatabase();
        await using var stores = new SqliteBotStoreProvider();
        long botId;

        await using (var before = Start(database, stores))
        {
            before.RegisterBehavior(new CountingBehavior { StorageScripts = V1() });
            var bot = await before.RegisterBot("counter", CountingBehavior.DefaultKey, "583:secret");
            await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
            botId = bot.Id;
        }

        await using var after = Start(database, stores);
        after.RegisterBehavior(new CountingBehavior { StorageScripts = V1AndV2() });
        after.Stores.Faults.FailScripts = true;
        var reconciled = await Reconcile(after);

        // The host turns exactly this failure into a startup abort: it exits without binding a port rather than
        // serving bots whose stores are behind the behavior addressing them. And the store is left whole on the
        // version it was already on.
        Assert.True(reconciled.IsFailed);
        Assert.Equal(1, (await after.Admin.StoreFor(botId))?.Version);
    }

    [Fact]
    public async Task Fifty_stores_are_all_upgraded_or_all_left_alone_and_the_outcome_is_reported()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior { StorageScripts = V1() });
        await RegisterFleet(platform, count: 50, firstToken: 5000);

        var upgraded = await Upgrade(platform, V1AndV2());

        // SC-005 at its stated scale, and reported either way — 50 upgraded here, and the failing case above
        // shows the other branch leaves all of them on the previous version.
        Assert.Equal(50, upgraded.Value.StoresUpgraded);
        var stores = await platform.Admin.ListStores();
        Assert.Equal(50, stores.Count);
        Assert.All(stores, store => Assert.Equal(2, store.Version));
    }

    // --- Helpers ------------------------------------------------------------------------------------

    private static IReadOnlyList<StorageScript> V1() =>
    [
        new(1, "create-counters", """
            CREATE TABLE IF NOT EXISTS counters (
                user_id BIGINT PRIMARY KEY,
                hits    BIGINT NOT NULL DEFAULT 0
            );
            """)
    ];

    private static IReadOnlyList<StorageScript> V1AndV2() =>
        [.. V1(), new StorageScript(2, "add-note", "ALTER TABLE counters ADD COLUMN note TEXT;")];

    private static async Task<IReadOnlyList<HostedBot>> RegisterFleet(
        PlatformTestHost platform, int count, int firstToken)
    {
        var bots = new List<HostedBot>(count);

        for (var index = 0; index < count; index++)
        {
            bots.Add(await platform.RegisterBot($"bot-{index}", CountingBehavior.DefaultKey, $"{firstToken + index}:secret"));
        }

        return bots;
    }

    private static Task<Result<UpgradeOutcome>> Upgrade(
        PlatformTestHost platform, IReadOnlyList<StorageScript> scripts) =>
        UpgradeMany(
            platform,
            new Dictionary<string, IReadOnlyList<StorageScript>>(StringComparer.Ordinal)
            {
                [CountingBehavior.DefaultKey] = scripts
            });

    /// <summary>
    /// The production fleet upgrade, resolved out of the running host — the same call
    /// <c>BehaviorExtensionService.Replace</c> makes, against the same catalog and the same engine.
    /// </summary>
    private static async Task<Result<UpgradeOutcome>> UpgradeMany(
        PlatformTestHost platform, IReadOnlyDictionary<string, IReadOnlyList<StorageScript>> sequences)
    {
        var outcome = Result.Ok(UpgradeOutcome.Nothing);

        await platform.InScope(async services =>
        {
            var bots = await services.GetRequiredService<IBotRegistry>().List(TestContext.Current.CancellationToken);
            outcome = await services.GetRequiredService<StorageMigrator>()
                .UpgradeFleet(sequences, bots, TestContext.Current.CancellationToken);
        });

        return outcome;
    }

    /// <summary>The production startup reconciliation, the one the host aborts on.</summary>
    private static async Task<Result<UpgradeOutcome>> Reconcile(PlatformTestHost platform)
    {
        var outcome = Result.Ok(UpgradeOutcome.Nothing);

        await platform.InScope(async services =>
            outcome = await services.GetRequiredService<StoreReconciliation>()
                .Reconcile(TestContext.Current.CancellationToken));

        return outcome;
    }

    private static PlatformTestHost Start(PlatformDatabase database, SqliteBotStoreProvider stores) =>
        PlatformTestHost.Start(new PlatformTestSettings { Database = database, Stores = stores });
}