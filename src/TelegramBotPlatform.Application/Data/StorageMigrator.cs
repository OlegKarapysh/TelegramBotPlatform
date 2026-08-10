namespace TelegramBotPlatform.Application.Data;

/// <summary>What an upgrade did, for the operator's response.</summary>
public sealed record UpgradeOutcome(int StoresUpgraded, int StoresCreated)
{
    public static UpgradeOutcome Nothing { get; } = new(0, 0);

    public bool TouchedNothing => StoresUpgraded == 0 && StoresCreated == 0;
}

/// <summary>
/// Sequences a behavior's storage scripts against the stores that need them: creating a store by running the
/// sequence from the beginning, and upgrading one by running its unapplied tail.
/// <para>
/// <b>Creation and upgrade are one mechanism</b>, which is the whole reason the scripts are carried with the
/// behavior rather than computed from a declared shape — a new bot's store is built by the same code that
/// advances an old one, so there is no second path to keep correct.
/// </para>
/// <para>
/// A fleet upgrade runs in <b>one</b> transaction across every affected store, under the cross-instance lock,
/// inside a total budget. That is what makes "every store reaches the new version, or none does" the
/// database's guarantee rather than a compensation routine that must itself be right under partial failure.
/// </para>
/// </summary>
public sealed class StorageMigrator(
    IBotStoreCatalog catalog,
    IBotStoreProvider provider,
    DataLimits limits,
    ILogger<StorageMigrator> logger)
{
    /// <summary>
    /// Gives one bot the store its behavior needs — creating it, or reattaching the one this bot and behavior
    /// already have — and carries it to the behavior's current version before the caller lets the bot serve.
    /// <para>
    /// Reattachment is keyed on the <em>Telegram</em> bot id, not the registry's, because removal deletes the
    /// registry row: a re-registered bot has a new internal id and would otherwise start empty.
    /// </para>
    /// </summary>
    public async Task<Result> EnsureStore(
        long botId,
        long telegramBotId,
        string behaviorKey,
        IReadOnlyList<StorageScript> scripts,
        CancellationToken cancellationToken)
    {
        var validated = ScriptSequence.Validate(scripts);
        if (validated.IsFailed)
        {
            return Result.Fail(validated.Errors);
        }

        if (validated.Value.Count == 0)
        {
            // The behavior has no storage, so the bot is never given a store and never asked for one.
            return Result.Ok();
        }

        using var budget = Budget(limits.RegistrationTimeout, cancellationToken);

        try
        {
            var existing = await catalog.Find(telegramBotId, behaviorKey, budget.Token);
            if (existing is not null)
            {
                await catalog.Attach(existing.Id, botId, budget.Token);
            }

            var outcome = await Run(
                [new StoreWork(existing, botId, telegramBotId, behaviorKey, validated.Value)], budget.Token);

            return outcome.IsFailed ? Result.Fail(outcome.Errors) : Result.Ok();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The registration budget elapsed rather than the caller giving up, and this MUST come back as a
            // Result: an escaping OperationCanceledException would sail past the caller's rollback check and
            // leave the registry row written behind a bot that has no store (FR-018).
            return new StoreUpgradeFailedError(
                $"Bot {botId}'s store was not ready within the {Describe(limits.RegistrationTimeout)} "
                + "registration budget, so nothing was registered.",
                botId,
                0);
        }
        catch (Exception exception)
        {
            return Result.Fail(
                Classify(exception, $"Bot {botId}'s store could not be prepared", botId, 0));
        }
    }

    /// <summary>
    /// Carries every store belonging to <paramref name="behaviors"/> to their current versions, atomically
    /// across all of them — creating the stores of assigned bots that have none, which is how a behavior that
    /// shipped no scripts in an earlier version becomes stateful without the operator re-registering anything.
    /// </summary>
    public async Task<Result<UpgradeOutcome>> UpgradeFleet(
        IReadOnlyDictionary<string, IReadOnlyList<StorageScript>> behaviors,
        IReadOnlyList<BotRegistration> bots,
        CancellationToken cancellationToken)
    {
        var sequences = new Dictionary<string, IReadOnlyList<StorageScript>>(StringComparer.Ordinal);

        foreach (var (key, scripts) in behaviors)
        {
            var validated = ScriptSequence.Validate(scripts);
            if (validated.IsFailed)
            {
                return Result.Fail<UpgradeOutcome>(validated.Errors);
            }

            if (validated.Value.Count > 0)
            {
                sequences[key] = validated.Value;
            }
        }

        if (sequences.Count == 0)
        {
            // No behavior in this package carries scripts, so no store is touched and the swap is not slowed
            // by a storage step. Deliberately short-circuited before the lock: taking it would serialise
            // every scriptless replacement behind every upgrade for no reason.
            return UpgradeOutcome.Nothing;
        }

        var assigned = bots.Where(bot => sequences.ContainsKey(bot.BehaviorKey)).ToArray();
        if (assigned.Length == 0)
        {
            return UpgradeOutcome.Nothing;
        }

        using var budget = Budget(limits.UpgradeBudget, cancellationToken);

        try
        {
            var work = new List<StoreWork>(assigned.Length);

            foreach (var bot in assigned)
            {
                var scripts = sequences[bot.BehaviorKey];
                var store = await catalog.Find(bot.TelegramBotId, bot.BehaviorKey, budget.Token);

                work.Add(new StoreWork(store, bot.Id, bot.TelegramBotId, bot.BehaviorKey, scripts));
            }

            return await Run(work, budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The transaction rolled back on its own disposal, so every store is already on the version it
            // started from. What remains is to say so, naming the budget, rather than letting the
            // cancellation escape as an exception the operator sees as a 500 (FR-034).
            return new UpgradeBudgetExceededError(
                $"The storage upgrade did not finish within its {Describe(limits.UpgradeBudget)} budget. "
                + "Every store was left on its previous version and the previous package is still serving.",
                limits.UpgradeBudget);
        }
        catch (Exception exception)
        {
            return Result.Fail<UpgradeOutcome>(Classify(exception, "The storage upgrade failed", null, 0));
        }
    }

    /// <summary>
    /// The one mechanism, for a whole batch: create the stores that do not exist by running their sequence
    /// from the beginning, advance the ones that do by running their unapplied tail, all in <b>one</b>
    /// transaction so the batch either lands whole or not at all (FR-019).
    /// <para>
    /// The catalog rows are the one part that cannot join that transaction — they are EF writes against the
    /// platform schema, not statements on this connection — so rows added here are tracked and taken back out
    /// by hand on any failure. A row pointing at a schema the rollback never left behind is exactly the
    /// partially applied store FR-018 forbids.
    /// </para>
    /// </summary>
    private async Task<Result<UpgradeOutcome>> Run(
        IReadOnlyList<StoreWork> work, CancellationToken cancellationToken)
    {
        if (work.Count == 0)
        {
            return UpgradeOutcome.Nothing;
        }

        var added = new List<long>();
        var versions = new List<(long StoreId, int Version)>();
        var created = 0;
        var upgraded = 0;

        try
        {
            await using (var session = await provider.BeginUpgrade(cancellationToken))
            {
                foreach (var item in work)
                {
                    var applied = item.Store is null
                        ? await CreateInto(session, added, item, cancellationToken)
                        : await AdvanceInto(session, item, cancellationToken);

                    if (applied.IsFailed)
                    {
                        // Returning without committing rolls back every store touched so far — including the
                        // ones that succeeded — which is the all-or-nothing guarantee itself rather than a
                        // compensation routine that has to be right under partial failure.
                        await Forget(added);

                        return Result.Fail<UpgradeOutcome>(applied.Errors);
                    }

                    if (applied.Value is not { } version)
                    {
                        continue;
                    }

                    versions.Add(version);

                    if (item.Store is null)
                    {
                        created++;
                    }
                    else
                    {
                        upgraded++;
                    }
                }

                await session.Commit(cancellationToken);
            }
        }
        catch
        {
            await Forget(added);

            throw;
        }

        // The catalog's version is a denormalised copy for reporting; the authoritative one is the history
        // inside the store, which just committed with the DDL it describes. Writing it after the commit means
        // a crash in between leaves the report stale, never the store wrong — and the next upgrade reads the
        // in-store history regardless, so it self-corrects.
        foreach (var (storeId, version) in versions)
        {
            await catalog.SetVersion(storeId, version, cancellationToken);
        }

        return new UpgradeOutcome(upgraded, created);
    }

    /// <summary>Builds one store from version 1 in the caller's transaction.</summary>
    private async Task<Result<(long StoreId, int Version)?>> CreateInto(
        IStoreUpgradeSession session, List<long> added, StoreWork item, CancellationToken cancellationToken)
    {
        var names = provider.NewStore();
        var record = await catalog.Add(
            item.TelegramBotId, item.BehaviorKey, item.BotId, names.SchemaName, names.RoleName, cancellationToken);

        added.Add(record.Id);

        await session.CreateStore(names.SchemaName, names.RoleName, cancellationToken);

        var applied = await Apply(session, record, item.Scripts, cancellationToken);
        if (applied.IsFailed)
        {
            return Result.Fail<(long, int)?>(applied.Errors);
        }

        logger.LogInformation(
            "Created store for bot {BotId} (behavior {BehaviorKey}) at version {Version}.",
            item.BotId, item.BehaviorKey, item.Scripts[^1].Version);

        return (record.Id, item.Scripts[^1].Version);
    }

    /// <summary>
    /// Runs the unapplied tail of one store's sequence in the caller's transaction, refusing first if its
    /// history says the package rewrote a script it already ran, or moved backwards.
    /// </summary>
    private static async Task<Result<(long StoreId, int Version)?>> AdvanceInto(
        IStoreUpgradeSession session, StoreWork item, CancellationToken cancellationToken)
    {
        var store = item.Store!;
        var history = await session.ReadHistory(store.SchemaName, cancellationToken);

        var refusal = Refuse(history, item.Scripts, store);
        if (refusal is not null)
        {
            return Result.Fail<(long, int)?>(refusal);
        }

        var highestApplied = history.Count == 0 ? 0 : history.Max(entry => entry.Version);
        var outstanding = item.Scripts.Where(script => script.Version > highestApplied).ToArray();
        if (outstanding.Length == 0)
        {
            return Result.Ok<(long, int)?>(null);
        }

        var ran = await Apply(session, store, outstanding, cancellationToken);

        return ran.IsFailed
            ? Result.Fail<(long, int)?>(ran.Errors)
            : Result.Ok<(long, int)?>((store.Id, outstanding[^1].Version));
    }

    /// <summary>
    /// Takes back the catalog rows a failed batch added. Deliberately on <see cref="CancellationToken.None"/>:
    /// the commonest reason to be here is that the batch's own budget elapsed, and cleaning up on the token
    /// that just fired would leave exactly the orphaned row this exists to prevent.
    /// </summary>
    private async Task Forget(List<long> added)
    {
        foreach (var storeId in added)
        {
            try
            {
                await catalog.Remove(storeId, CancellationToken.None);
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception,
                    "Could not remove catalog row {StoreId} for a store whose creation was rolled back.",
                    storeId);
            }
        }

        added.Clear();
    }

    private static async Task<Result> Apply(
        IStoreUpgradeSession session,
        BotStoreRecord store,
        IReadOnlyList<StorageScript> scripts,
        CancellationToken cancellationToken)
    {
        foreach (var script in scripts)
        {
            try
            {
                await session.ApplyScript(store.SchemaName, script, ScriptSequence.Checksum(script), cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return Result.Fail(Classify(
                    exception,
                    $"Storage script \"{script.Name}\" (version {script.Version}) failed for bot {store.BotId}",
                    store.BotId,
                    script.Version));
            }
        }

        return Result.Ok();
    }

    /// <summary>
    /// The two historical rules, checked per store before anything runs: a script already applied may not
    /// have changed, and the package may not be behind the store.
    /// </summary>
    private static StoreError? Refuse(
        IReadOnlyList<AppliedScript> history, IReadOnlyList<StorageScript> scripts, BotStoreRecord store)
    {
        var applied = history.Count == 0 ? 0 : history.Max(entry => entry.Version);
        var highest = scripts[^1].Version;

        if (highest < applied)
        {
            return new ScriptDowngradeError(
                $"The package's highest storage script is version {highest}, but bot {store.BotId}'s store has "
                + $"already applied version {applied}. There are no down-migrations.",
                highest,
                applied);
        }

        foreach (var entry in history)
        {
            var shipped = scripts.FirstOrDefault(script => script.Version == entry.Version);
            if (shipped is null)
            {
                return new ScriptHistoryRewrittenError(
                    $"Bot {store.BotId}'s store has applied storage script version {entry.Version} "
                    + $"(\"{entry.Name}\"), which this package no longer ships.",
                    entry.Version,
                    entry.Name);
            }

            if (!string.Equals(ScriptSequence.Checksum(shipped), entry.Checksum, StringComparison.Ordinal))
            {
                return new ScriptHistoryRewrittenError(
                    $"Storage script \"{shipped.Name}\" (version {shipped.Version}) has changed since bot "
                    + $"{store.BotId}'s store applied it. History is not rewritten under a store that ran it; "
                    + "ship the change as a further script instead.",
                    shipped.Version,
                    shipped.Name);
            }
        }

        return null;
    }

    /// <summary>
    /// The operation's own deadline, linked with the caller's. Cancelling it rolls the transaction back and
    /// the caller reports a budget refusal rather than a hung admin request.
    /// </summary>
    private static CancellationTokenSource Budget(TimeSpan budget, CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(budget);

        return source;
    }

    /// <summary>
    /// Separates "the database is not there" from "this script does not work", because an operator has to do
    /// two different things about them and the admin API answers them with two different statuses (503 versus
    /// 409). Only the adapter knows which an engine error was, so this reads the kind it already translated
    /// rather than inspecting an exception type of its own.
    /// </summary>
    private static Error Classify(Exception exception, string context, long? botId, int version) =>
        exception is StoreFailureException { Kind: StoreFailureKind.Unavailable }
            ? new DataStoreUnavailableError($"{context}: the database could not be reached. {exception.Message}")
            : new StoreUpgradeFailedError($"{context}: {exception.Message}", botId, version);

    private static string Describe(TimeSpan budget) =>
        budget < TimeSpan.FromMinutes(1)
            ? $"{budget.TotalSeconds:0.#}s"
            : $"{budget.TotalMinutes:0.#}m";

    /// <summary>
    /// One store's share of a batch. <see cref="Store"/> is <see langword="null"/> for a bot that has none yet,
    /// which is the only thing that decides whether the sequence runs from the beginning or from its tail.
    /// </summary>
    private sealed record StoreWork(
        BotStoreRecord? Store,
        long BotId,
        long TelegramBotId,
        string BehaviorKey,
        IReadOnlyList<StorageScript> Scripts);
}