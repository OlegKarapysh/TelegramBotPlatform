namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// One bot's data is not another's, and none of it is the platform's own — whatever statement a behavior
/// submits, because nothing above the connection reads the statement at all.
/// <para>
/// <b>What this file can and cannot show offline.</b> The property holds here because every store is a separate
/// SQLite database this provider never <c>ATTACH</c>es. The <em>mechanism that ships</em> is a Postgres role
/// whose reach is revoked, and it is proved in <c>Postgres/PostgresIsolationTests</c> — along with the two
/// things no in-process engine can demonstrate: that a refusal is classified as
/// <see cref="OutOfBoundsError"/> from the engine's privilege error, and that runtime DDL is refused at all
/// (SQLite has no per-connection privilege to withhold). What is asserted here is the part that must hold on
/// both: the statement fails, the bot stays up, its own store keeps working, and the other bot's data is
/// untouched.
/// </para>
/// </summary>
public sealed class DataIsolationTests
{
    [Fact]
    public async Task Nothing_one_bot_writes_is_readable_while_handling_another_bots_update()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var first = await platform.RegisterBot("first", CountingBehavior.DefaultKey, "540:secret");
        var second = await platform.RegisterBot("second", CountingBehavior.DefaultKey, "541:secret");

        await first.DeliverAndAwaitReply("note:first-bots-secret", TestContext.Current.CancellationToken);
        var secondReplies = await second.DeliverAndAwaitReply("read-note", TestContext.Current.CancellationToken);

        // Same behavior, same statement, same table name — and the second bot sees no row at all, because the
        // table it addressed is not the one the first bot wrote to.
        Assert.Equal("no-row", secondReplies[^1]);
    }

    [Fact]
    public async Task A_statement_naming_another_bots_store_fails_rather_than_reaching_it()
    {
        await using var platform = PlatformTestHost.Start();
        var behavior = platform.RegisterBehavior(new CountingBehavior());
        var first = await platform.RegisterBot("first", CountingBehavior.DefaultKey, "542:secret");
        var second = await platform.RegisterBot("second", CountingBehavior.DefaultKey, "543:secret");
        await first.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        var target = await SchemaOf(platform, first.Id);

        var replies = await second.DeliverAndAwaitReply($"reach:{target}", TestContext.Current.CancellationToken);

        // Named explicitly and by the correct name, which is the point: isolation cannot depend on a behavior
        // not knowing where to look, because a behavior that guesses right must still be refused.
        Assert.StartsWith("failed:", replies[^1]);
        Assert.NotEmpty(behavior.Failures);
    }

    [Fact]
    public async Task A_statement_reaching_for_the_platforms_own_tables_fails()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "544:secret");

        var registry = await bot.DeliverAndAwaitReply("reach:platform.\"Bots\"", TestContext.Current.CancellationToken);
        var keyRing = await bot.DeliverAndAwaitReply(
            "reach:platform.\"DataProtectionKeys\"", TestContext.Current.CancellationToken);

        // The bot registry and the key ring: the two the token encryption would be pointless without.
        Assert.StartsWith("failed:", registry[^1]);
        Assert.StartsWith("failed:", keyRing[^1]);
    }

    [Fact]
    public async Task A_refused_statement_leaves_the_bot_up_and_its_own_store_usable()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "545:secret");
        await bot.DeliverAndAwaitReply("reach:platform.\"Bots\"", TestContext.Current.CancellationToken);

        var replies = await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        // The refusal contained itself: the very next update against this bot's own store works normally, and
        // the bot was never taken down by the attempt.
        Assert.Contains("hits=1", replies[^1]);
        Assert.Equal(nameof(BotStatus.Active), (await bot.Current()).Status);
    }

    [Fact]
    public async Task A_bot_refused_at_the_boundary_does_not_become_failing()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var bot = await platform.RegisterBot("counter", CountingBehavior.DefaultKey, "546:secret");

        for (var attempt = 0; attempt < 5; attempt++)
        {
            await bot.DeliverAndAwaitReply("reach:platform.\"Bots\"", TestContext.Current.CancellationToken);
        }

        // Offline these arrive as StatementFailedError, which DOES count — so this asserts the health path is
        // reached and the bot is not silently disabled, not that the boundary classification is right. That
        // distinction is what PostgresIsolationTests exists to settle.
        Assert.NotEqual(nameof(BotStatus.Disabled), (await bot.Current()).Status);
        Assert.Contains("hits=1", (await bot.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken))[^1]);
    }

    [Fact]
    public async Task No_other_bots_data_changes_when_one_attempts_to_reach_it()
    {
        await using var platform = PlatformTestHost.Start();
        platform.RegisterBehavior(new CountingBehavior());
        var first = await platform.RegisterBot("first", CountingBehavior.DefaultKey, "547:secret");
        var second = await platform.RegisterBot("second", CountingBehavior.DefaultKey, "548:secret");
        await first.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);
        var target = await SchemaOf(platform, first.Id);

        await second.DeliverAndAwaitReply($"reach:{target}", TestContext.Current.CancellationToken);
        var firstReplies = await first.DeliverAndAwaitReply("count", TestContext.Current.CancellationToken);

        Assert.Contains("hits=2", firstReplies[^1]);
    }

    /// <summary>
    /// Where a bot's store actually lives. The admin API deliberately never reveals this, so a test that wants
    /// a behavior to name a real other store has to read it from the catalog — which is also the point: the
    /// name is not a secret, and isolation must not rely on it being one.
    /// </summary>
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
}