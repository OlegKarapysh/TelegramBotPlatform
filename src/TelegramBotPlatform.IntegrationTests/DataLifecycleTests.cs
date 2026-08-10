namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// The operator's journey, end to end and through the admin API only: upload a data-using behavior, register
/// bots against it, and find their data still there after a redeploy — with no database step of their own at
/// any point.
/// <para>
/// The counter behavior used here is the real uploaded sample wherever the point is the extension path, and an
/// in-process one where the point is the lifecycle. Both go through the same production migrator.
/// </para>
/// </summary>
public sealed class DataLifecycleTests
{
    [Fact]
    public async Task Uploading_a_data_using_behavior_makes_it_available_and_creates_no_store()
    {
        await using var platform = PlatformTestHost.Start();

        var uploaded = await platform.Admin.UploadBehaviorOk(DataSamplePlugin.FileName, DataSamplePlugin.Bytes);

        // Upload makes a behavior available; registration is what creates stores. Nothing to create yet,
        // because nothing is assigned to it.
        Assert.Equal([DataSamplePlugin.BehaviorKey], uploaded.Loaded);
        Assert.Contains(
            DataSamplePlugin.BehaviorKey,
            (await platform.Admin.ListBehaviors()).Behaviors.Select(behavior => behavior.Key));
        Assert.Empty(await platform.Admin.ListStores());
    }

    [Fact]
    public async Task An_invalid_script_sequence_is_refused_and_the_behavior_is_not_made_available()
    {
        await using var platform = PlatformTestHost.Start();
        var behavior = new CountingBehavior("gap-sequence")
        {
            // Starts at 2: "the highest version applied" would stop meaning "everything up to here has run".
            StorageScripts = [new StorageScript(2, "second", "CREATE TABLE counters (user_id BIGINT);")]
        };

        var registered = platform.Services.GetRequiredService<IBehaviorCatalog>().Register(behavior, "test");
        var response = await platform.Admin.RegisterBot("counter", behavior.Key, "520:secret");

        // The refusal names the reason rather than making the operator guess which script is wrong.
        Assert.True(registered.IsSuccess);
        await AdminApi.AssertStatus(response, HttpStatusCode.BadRequest);
        var error = await response.ReadError();
        Assert.Contains("no gaps", error.Error, StringComparison.Ordinal);
        Assert.Empty(await platform.Admin.ListStores());
    }

    [Fact]
    public async Task Registering_a_bot_creates_and_carries_its_store_before_it_serves()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior { StorageScripts = TwoScripts() });

        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "521:secret");

        // At version 2 the moment the bot exists — the receiver is started after the store, so no update can
        // arrive against a store that is missing or behind the behavior addressing it.
        var store = await platform.Admin.StoreFor(bot.Id);
        Assert.NotNull(store);
        Assert.Equal(2, store.Version);
        Assert.Equal(CountingBehavior.DefaultKey, store.BehaviorKey);
    }

    [Fact]
    public async Task A_bot_whose_store_cannot_be_created_is_not_left_registered()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        platform.Stores.Faults.FailScripts = true;

        var response = await platform.Admin.RegisterBot("counter", CountingBehavior.DefaultKey, "522:secret");

        // The registry write is undone and no catalog row survives: the store step is the second thing that can
        // fail after the registry has been written, and it inherits the posture setWebhook already had.
        await AdminApi.AssertStatus(response, HttpStatusCode.Conflict);
        Assert.Empty(await platform.Admin.ListBots());
        Assert.Empty(await platform.Admin.ListStores());
    }

    [Fact]
    public async Task Two_bots_on_one_behavior_each_get_their_own_store()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var first = await platform.RegisterBot("first", CountingBehavior.DefaultKey, "523:secret");
        var second = await platform.RegisterBot("second", CountingBehavior.DefaultKey, "524:secret");

        await first.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        await first.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        var secondReplies = await second.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        // The second bot starts at 1 while the first is at 2 — two stores, not one shared table filtered by
        // whoever remembered to filter it.
        Assert.Contains("hits=1", secondReplies[^1]);
        var stores = await platform.Admin.ListStores();
        Assert.Equal(2, stores.Count);
        Assert.Equal(2, stores.Select(store => store.TelegramBotId).Distinct().Count());
    }

    [Fact]
    public async Task Both_bots_data_survives_a_redeploy_without_re_running_a_script()
    {
        var database = new PlatformDatabase();
        await using var stores = new SqliteBotStoreProvider();
        long firstId;
        long secondId;

        await using (var before = Start(database, stores))
        {
            before.RegisterBehavior(new CountingBehavior());
            var first = await before.RegisterBot("first", CountingBehavior.DefaultKey, "525:secret");
            var second = await before.RegisterBot("second", CountingBehavior.DefaultKey, "526:secret");
            await first.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
            await first.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
            await second.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
            (firstId, secondId) = (first.Id, second.Id);
        }

        await using var after = Start(database, stores);
        after.RegisterBehavior(new CountingBehavior());
        var firstAfter = await (await after.Bot(firstId))
            .DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        var secondAfter = await (await after.Bot(secondId))
            .DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        // Intact and still distinct. Both continue their own counts, which they could not do if the restart had
        // rebuilt either store or crossed them over.
        Assert.Contains("hits=3", firstAfter[^1]);
        Assert.Contains("hits=2", secondAfter[^1]);
    }

    [Fact]
    public async Task The_offline_suite_runs_the_real_sequencing_rather_than_a_stand_in_for_it()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior { StorageScripts = TwoScripts() });
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "527:secret");

        var replies = await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        IReadOnlyList<AppliedScript> history = [];
        await platform.InScope(async services =>
        {
            var store = await services.GetRequiredService<IBotStoreCatalog>()
                .ForBot(bot.Id, TestContext.Current.CancellationToken);
            Assert.NotNull(store);
            history = await platform.Stores.ReadAppliedHistory(
                store.SchemaName, TestContext.Current.CancellationToken);
        });

        // The store's own history table was written by the production migrator, inside the transaction that ran
        // the DDL — not seeded by test setup. And the reply reads the column the second script added, which is
        // only there if that script ran. This is what FR-033 means by "rather than substitutes".
        Assert.Equal([1, 2], history.Select(entry => entry.Version));
        Assert.Contains("note-absent=True", replies[^1]);
    }

    /// <summary>
    /// Version 1 creates the table; version 2 adds to it. The smallest sequence that can tell "the scripts ran
    /// in order" apart from "something created a table".
    /// </summary>
    private static IReadOnlyList<StorageScript> TwoScripts() =>
    [
        new(1, "create-counters", """
            CREATE TABLE IF NOT EXISTS counters (
                user_id BIGINT PRIMARY KEY,
                hits    BIGINT NOT NULL DEFAULT 0
            );
            """),
        new(2, "add-note", "ALTER TABLE counters ADD COLUMN note TEXT;")
    ];

    private static PlatformTestHost Start(PlatformDatabase database, SqliteBotStoreProvider stores) =>
        PlatformTestHost.Start(new PlatformTestSettings { Database = database, Stores = stores });
}