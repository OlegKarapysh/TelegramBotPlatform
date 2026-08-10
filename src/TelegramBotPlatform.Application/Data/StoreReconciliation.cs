namespace TelegramBotPlatform.Application.Data;

/// <summary>
/// Brings every registered bot's store up to the current version of the behavior addressing it (FR-035).
/// <para>
/// A package replacement is <b>not</b> the only way a behavior's scripts advance. A built-in behavior has no
/// package, so its scripts move when a new image is deployed with no admin call anywhere in the sequence.
/// Without this pass a built-in that gains a v2 script would strand every existing bot on v1 permanently —
/// there would be nothing left to trigger the upgrade.
/// </para>
/// <para>
/// It runs through the same migrator, the same one-transaction batch and the same cross-instance lock a
/// replacement uses, so the all-or-nothing rule is identical and two instances starting together upgrade once.
/// The host calls it before it serves and <b>aborts startup</b> if it fails, for the same reason an unreadable
/// extension store aborts startup: a bot serving against a store behind the behavior addressing it fails every
/// update, and failing to bind a port is the far safer outcome.
/// </para>
/// </summary>
public sealed class StoreReconciliation(
    IBotRegistry botRegistry,
    IBehaviorCatalog behaviorCatalog,
    StorageMigrator migrator,
    ILogger<StoreReconciliation> logger)
{
    public async Task<Result<UpgradeOutcome>> Reconcile(CancellationToken cancellationToken = default)
    {
        var bots = await botRegistry.List(cancellationToken);
        if (bots.Count == 0)
        {
            return UpgradeOutcome.Nothing;
        }

        // Only the behaviors bots are actually assigned to, and only the ones that ship scripts. The migrator
        // short-circuits an empty set before taking the lock, so a platform of scriptless bots pays nothing.
        var sequences = new Dictionary<string, IReadOnlyList<StorageScript>>(StringComparer.Ordinal);

        foreach (var key in bots.Select(bot => bot.BehaviorKey).Distinct(StringComparer.Ordinal))
        {
            if (behaviorCatalog.TryGet(key, out var behavior) && behavior is { StorageScripts.Count: > 0 })
            {
                sequences[key] = behavior.StorageScripts;
            }
        }

        if (sequences.Count == 0)
        {
            return UpgradeOutcome.Nothing;
        }

        var reconciled = await migrator.UpgradeFleet(sequences, bots, cancellationToken);
        if (reconciled.IsSuccess && !reconciled.Value.TouchedNothing)
        {
            logger.LogInformation(
                "Reconciled bot stores: {Upgraded} upgraded, {Created} created.",
                reconciled.Value.StoresUpgraded,
                reconciled.Value.StoresCreated);
        }

        return reconciled;
    }
}