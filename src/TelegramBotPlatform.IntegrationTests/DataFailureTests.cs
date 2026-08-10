namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// Storage failing is one bot's problem, not the platform's: the affected bot is marked <c>Failing</c> and
/// recovers on its next success, every other bot keeps replying, nothing is left held after an update, and the
/// admin API keeps working.
/// <para>
/// The negative claims here are all checked the way this suite requires — by sending a valid update afterwards
/// and waiting for its reply — never by sleeping and hoping nothing happened.
/// </para>
/// </summary>
public sealed class DataFailureTests
{
    [Fact]
    public async Task Repeated_storage_failures_mark_only_that_bot_failing()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var failing = await platform.RegisterBot("failing", CountingBehavior.DefaultKey, "600:secret");
        var healthy = await platform.RegisterBot("healthy", CountingBehavior.DefaultKey, "601:secret");
        platform.Stores.Faults.StatementFailure = StoreFailureKind.Unavailable;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await failing.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        }

        await Wait.Until(
            async () => (await failing.Current()).Status == nameof(BotStatus.Failing),
            () => "the failing bot to be marked Failing after its third consecutive storage failure",
            TestContext.Current.CancellationToken);
        Assert.Equal(nameof(BotStatus.Active), (await healthy.Current()).Status);
    }

    [Fact]
    public async Task A_bot_marked_failing_for_storage_recovers_on_its_next_success()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "602:secret");
        platform.Stores.Faults.StatementFailure = StoreFailureKind.Unavailable;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        }

        platform.Stores.Faults.StatementFailure = null;
        await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        await Wait.Until(
            async () => (await bot.Current()).Status == nameof(BotStatus.Active),
            () => "the bot to stop being Failing once a statement succeeded",
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_bot_whose_storage_fails_does_not_slow_or_break_another_bot()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        platform.RegisterBehavior(new CountingBehavior("other-counter"));
        var broken = await platform.RegisterBot("broken", CountingBehavior.DefaultKey, "603:secret");
        var working = await platform.RegisterBot("working", "other-counter", "604:secret");
        await platform.BreakOnly(broken.Id);
        platform.Stores.Faults.StatementFailure = StoreFailureKind.Unavailable;

        var brokenReplies = await broken.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        var replies = await working.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        // The fault is still injected while the second bot is served, which is what makes this about containment
        // rather than about recovery: one bot's store is unreachable and the other's is not.
        Assert.Equal($"failed: {nameof(DataStoreUnavailableError)}", brokenReplies[^1]);
        Assert.Contains("hits=1", replies[^1]);
    }

    [Fact]
    public async Task A_behavior_that_throws_mid_transaction_leaves_nothing_held()
    {
        await using var platform = PlatformTestHost.Start();
        var behavior = platform.RegisterBehavior(new ThrowingUnitBehavior());
        var bot = await platform.RegisterBot("thrower", ThrowingUnitBehavior.DefaultKey, "605:secret");

        behavior.Throw = true;
        await bot.DeliverOk("boom");
        behavior.Throw = false;
        var replies = await bot.DeliverAndAwaitReply("read", TestContext.Current.CancellationToken);

        // The update that threw is gone — its connection returned, its open transaction rolled back with the
        // scope — and the next update is served normally against a store with no half-written row in it.
        Assert.Equal("rows=0", replies[^1]);
    }

    [Fact]
    public async Task The_admin_api_keeps_working_while_the_store_engine_is_down()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var storageBot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "606:secret");
        var plainBot = await platform.RegisterBot("echo", "echo", "607:secret");
        platform.Stores.Faults.SessionFailure = StoreFailureKind.Unavailable;

        var listed = await platform.Admin.ListBots();
        await platform.Admin.DisableBotOk(plainBot.Id);
        await platform.Admin.EnableBotOk(plainBot.Id);
        await platform.Admin.RotateTokenOk(plainBot.Id, "607:rotated");
        await platform.Admin.RemoveBotOk(plainBot.Id);

        // FR-030's asymmetry: none of these touch a store, so none of them may be taken down by one being
        // unreachable. The bot that DOES use storage is still registered and still listed throughout.
        Assert.Equal(2, listed.Count);
        Assert.Single(await platform.Admin.ListBots());
        Assert.Equal(nameof(BotStatus.Active), (await platform.Admin.GetBotOk(storageBot.Id)).Status);
    }

    [Fact]
    public async Task Registering_against_a_storage_using_behavior_fails_while_the_store_engine_is_down()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        platform.Stores.Faults.UpgradeFailure = StoreFailureKind.Unavailable;

        var response = await platform.Admin.RegisterBot("counter", CountingBehavior.DefaultKey, "608:secret");

        // A clear reason and a 503 rather than a bot registered without a store — which would serve, fail every
        // update, and give the operator nothing to act on.
        await AdminApi.AssertStatus(response, HttpStatusCode.ServiceUnavailable);
        Assert.Empty(await platform.Admin.ListBots());
        Assert.Empty(await platform.Admin.ListStores());
    }

    [Fact]
    public async Task Registering_against_a_scriptless_behavior_still_works_while_the_store_engine_is_down()
    {
        await using var platform = PlatformTestHost.Start();
        platform.Stores.Faults.SessionFailure = StoreFailureKind.Unavailable;

        var bot = await platform.RegisterBot("echo", "echo", "609:secret");

        // The other half of the same asymmetry: a bot that will never ask for a store is never held up by one.
        var replies = await bot.DeliverAndAwaitReply("hello", TestContext.Current.CancellationToken);
        Assert.Contains("hello", replies[^1]);
    }

    [Fact]
    public async Task Two_concurrent_read_then_write_units_do_not_silently_lose_one_of_the_writes()
    {
        await using var platform = PlatformTestHost.Start();
        var behavior = platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "610:secret");
        await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        var first = bot.Deliver("conflict");
        var second = bot.Deliver("conflict");
        await Task.WhenAll(first, second);
        var replies = await bot.Client.WaitForSentMessages(3, TestContext.Current.CancellationToken);

        // Both updates ran a read-then-write unit against the same row. Under READ COMMITTED one would silently
        // overwrite the other; here either both commit in sequence or one is TOLD it conflicted, and the
        // behavior — not the platform — decides whether re-running its logic is safe.
        var outcomes = replies.Skip(1).ToArray();
        Assert.Equal(2, outcomes.Length);
        Assert.All(outcomes, outcome => Assert.True(
            outcome == "conflict-committed" || outcome.StartsWith("conflict-failed:", StringComparison.Ordinal),
            $"unexpected outcome \"{outcome}\"."));
        Assert.All(
            behavior.Failures,
            failure => Assert.True(
                failure is WriteConflictError,
                $"a conflicting unit must fail as WriteConflictError, not {failure.GetType().Name}."));
    }

    /// <summary>
    /// Writes inside a unit and then throws, on demand — the abandoned update FR-029 is about. A behavior that
    /// returns a failure is the ordinary path; one that throws out of the middle of a transaction is the case
    /// where nothing above it gets a chance to clean up.
    /// </summary>
    private sealed class ThrowingUnitBehavior : IBotBehavior
    {
        public const string DefaultKey = "test-throwing-unit";

        public string Key => DefaultKey;

        public string DisplayName => "Throwing unit";

        public string ContractVersion => BehaviorContractVersion.Current;

        public bool Throw { get; set; }

        public IReadOnlyList<StorageScript> StorageScripts =>
        [
            new(1, "create-rows", "CREATE TABLE IF NOT EXISTS rows_written (id BIGINT PRIMARY KEY);")
        ];

        public async Task HandleUpdate(IBotUpdateContext context, CancellationToken cancellationToken)
        {
            if (Throw)
            {
                await context.Data.InTransaction<int>(
                    async unit =>
                    {
                        await unit.Execute(
                            "INSERT INTO rows_written (id) VALUES (1);",
                            new Dictionary<string, object?>(),
                            cancellationToken);

                        throw new InvalidOperationException("This behavior abandoned its update mid-transaction.");
                    },
                    cancellationToken);

                return;
            }

            var read = await context.Data.Query(
                "SELECT id FROM rows_written;", new Dictionary<string, object?>(), cancellationToken);

            await context.Client.SendMessage(
                context.Update.Message!.Chat.Id,
                read.IsFailed ? $"failed: {read.Errors[0].GetType().Name}" : $"rows={read.Value.Count}",
                cancellationToken: cancellationToken);
        }
    }
}