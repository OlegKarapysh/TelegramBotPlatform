namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// The operator surface over bot stores: what <c>GET /admin/stores</c> reports, and the one call that destroys
/// data — refused while the bot is enabled, confirmed when it is not.
/// <para>
/// The asymmetry these tests pin is the whole of FR-022 and FR-023: removing a bot or a behavior never destroys
/// a store, so a mistaken removal is recoverable, while destroying one is explicit, irreversible and confirmed.
/// </para>
/// </summary>
public sealed class DataOperatorTests
{
    [Fact]
    public async Task The_store_listing_reports_the_bot_the_behavior_and_the_version()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "530:secret");

        var stores = await platform.Admin.ListStores();

        var store = Assert.Single(stores);
        Assert.Equal(bot.Id, store.BotId);
        Assert.Equal(CountingBehavior.DefaultKey, store.BehaviorKey);
        Assert.Equal(1, store.Version);
        Assert.False(store.Orphaned);
        // Null until the first sweep, and deliberately so: the figure reported here is the one the footprint
        // limit is compared against, never a live measurement taken for the response.
        Assert.Null(store.Bytes);
        Assert.Null(store.MeasuredAt);
    }

    [Fact]
    public async Task Destroying_the_store_of_an_enabled_bot_is_refused_naming_the_reason()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "531:secret");

        var response = await platform.Admin.DestroyStore(bot.Id);

        await AdminApi.AssertStatus(response, HttpStatusCode.Conflict);
        Assert.Contains("Disable the bot first", (await response.ReadError()).Error, StringComparison.Ordinal);
        Assert.Single(await platform.Admin.ListStores());
    }

    [Fact]
    public async Task Destroying_the_store_of_a_disabled_bot_is_confirmed_with_what_it_destroyed()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "532:secret");
        await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        await platform.Admin.DisableBotOk(bot.Id);

        var destroyed = await platform.Admin.DestroyStoreOk(bot.Id);

        Assert.True(destroyed.Destroyed);
        Assert.Equal(bot.Id, destroyed.BotId);
        Assert.Equal(CountingBehavior.DefaultKey, destroyed.BehaviorKey);
        Assert.Empty(await platform.Admin.ListStores());
    }

    [Fact]
    public async Task Destroying_a_store_for_a_bot_that_has_none_is_a_not_found()
    {
        await using var platform = PlatformTestHost.Start();
        var bot = await platform.RegisterBot("echo", "echo", "533:secret");
        await platform.Admin.DisableBotOk(bot.Id);

        var response = await platform.Admin.DestroyStore(bot.Id);

        await AdminApi.AssertStatus(response, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Re_enabling_a_bot_whose_store_was_destroyed_gives_it_a_fresh_empty_one()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "534:secret");
        await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        await platform.Admin.DisableBotOk(bot.Id);
        await platform.Admin.DestroyStoreOk(bot.Id);

        await platform.Admin.EnableBotOk(bot.Id);
        var replies = await (await platform.Bot(bot.Id))
            .DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        // Back to 1, at the behavior's current version, through the same create-or-reattach path registration
        // uses — there is no separate recreate mechanism to get wrong.
        Assert.Contains("hits=1", replies[^1]);
        Assert.Equal(1, (await platform.Admin.StoreFor(bot.Id))?.Version);
    }

    [Fact]
    public async Task Removing_a_bot_orphans_its_store_rather_than_destroying_it()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "535:secret");
        await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        await platform.Admin.RemoveBotOk(bot.Id);

        // Data outlives the registration, so a mistaken removal is recoverable. Destroying it is a separate,
        // explicit act — which is the asymmetry with the model credential, that goes with the bot.
        var store = Assert.Single(await platform.Admin.ListStores());
        Assert.True(store.Orphaned);
        Assert.Null(store.BotId);
    }

    [Fact]
    public async Task Re_registering_the_same_bot_reattaches_it_to_its_data()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var first = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "536:secret");
        await first.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        await platform.Admin.RemoveBotOk(first.Id);

        var again = await platform.RegisterBot("counter again", CountingBehavior.DefaultKey, "536:secret");
        var replies = await again.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        // A new registry id, the same Telegram id — which is exactly why the store is keyed on the latter. The
        // operator gets their data back rather than an empty bot.
        Assert.NotEqual(first.Id, again.Id);
        Assert.Contains("hits=2", replies[^1]);
        Assert.Single(await platform.Admin.ListStores());
    }

    [Fact]
    public async Task Re_registering_against_a_different_behavior_starts_empty_and_leaves_the_old_store_orphaned()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        platform.RegisterBehavior(new CountingBehavior("other-counter"));
        var first = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "537:secret");
        await first.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        await platform.Admin.RemoveBotOk(first.Id);

        var again = await platform.RegisterBot("counter again", "other-counter", "537:secret");
        var replies = await again.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        // A store belongs to one bot AND one behavior. The first behavior's data is never handed to a behavior
        // that did not write it — it is left orphaned and reclaimable instead.
        Assert.Contains("hits=1", replies[^1]);
        var stores = await platform.Admin.ListStores();
        Assert.Equal(2, stores.Count);
        Assert.Single(stores, store => store.Orphaned && store.BehaviorKey == CountingBehavior.DefaultKey);
    }

    [Fact]
    public async Task An_orphaned_store_is_destroyable_by_the_telegram_id_it_belonged_to()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "538:secret");
        await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        await platform.Admin.RemoveBotOk(bot.Id);

        var destroyed = await platform.Admin.DestroyStoreOk(538);

        // Removing the bot took its registry id with it, so the Telegram id is the only identity the store still
        // carries — and an orphan has no enabled bot, so the 409 can never block reclaiming one.
        Assert.True(destroyed.Destroyed);
        Assert.Equal(538, destroyed.TelegramBotId);
        Assert.Empty(await platform.Admin.ListStores());
    }

    [Fact]
    public async Task Removing_a_behavior_package_destroys_no_store_and_leaves_them_findable_again()
    {
        await using var platform = PlatformTestHost.Start();
        await platform.Admin.UploadBehaviorOk(DataSamplePlugin.FileName, DataSamplePlugin.Bytes);
        var bot = await platform.RegisterBot("counter", DataSamplePlugin.BehaviorKey, "539:secret");
        await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);
        await platform.Admin.RemoveBotOk(bot.Id);
        await platform.Admin.RemoveBehaviorOk(DataSamplePlugin.FileName);
        var afterRemoval = await platform.Admin.ListStores();

        await platform.Admin.UploadBehaviorOk(DataSamplePlugin.FileName, DataSamplePlugin.Bytes);
        var again = await platform.RegisterBot("counter again", DataSamplePlugin.BehaviorKey, "539:secret");
        var replies = await again.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);

        // The store survived the behavior being retired and was found again by (TelegramBotId, BehaviorKey) when
        // the same package came back — with its row still in it, so the count continues at 2.
        Assert.Single(afterRemoval);
        Assert.Equal("That's 2 message(s) from you.", replies[^1]);
    }
}