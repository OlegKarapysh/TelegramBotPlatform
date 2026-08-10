namespace TelegramBotPlatform.Application;

/// <summary>
/// Orchestrates bot fleet management for the admin API: validates a candidate bot against the behavior
/// catalog and Telegram itself before ever touching the registry, then hands the running receiver
/// over to <see cref="IBotLifecycle"/> — never both at once, so a bot is either fully registered and
/// running, or not registered at all.
/// <para>
/// Bringing the receiver up is the step that can still fail after the registry has been written, because
/// it talks to Telegram (<c>setWebhook</c>) on a connection that may be down and a URL that may be
/// misconfigured. Every call that starts a receiver therefore undoes its own registry write when that
/// happens, so the two systems cannot end up disagreeing — and reports a refusal rather than letting the
/// exception escape as an opaque 500.
/// </para>
/// </summary>
public sealed class BotRegistrationService(
    IBotRegistry botRegistry,
    IBehaviorCatalog behaviorCatalog,
    ITokenProtector tokenProtector,
    IBotTokenValidator botTokenValidator,
    IBotLifecycle botLifecycle,
    BotFailureCounter failureCounter,
    ModelRateLimiter modelRateLimiter,
    IModelConfigurationStore modelConfigurationStore,
    IModelCredentialStore modelCredentialStore,
    IModelUsageStore modelUsageStore,
    IBotStoreCatalog botStoreCatalog,
    StorageMigrator storageMigrator,
    StoreConnectionAllowance connectionAllowance)
{
    public async Task<Result<BotRegistration>> Register(
        string label,
        string behaviorKey,
        string token,
        BotModelSettings? model = null,
        CancellationToken cancellationToken = default)
    {
        if (!behaviorCatalog.TryGet(behaviorKey, out var behavior))
        {
            return new Error($"Unknown behavior \"{behaviorKey}\".");
        }

        // Both model checks run BEFORE anything is written. A behavior that cannot function without a model
        // must not leave a bot behind when the operator forgot to supply one, and a structurally invalid
        // model object must not either — so neither refusal can leave the registry and the configuration
        // disagreeing about whether this bot exists.
        if (behavior is { RequiresModelConfiguration: true } && model is null)
        {
            return new Error(
                $"Behavior \"{behaviorKey}\" requires model configuration. "
                + "Supply a \"model\" object with at least a model name.");
        }

        if (model is not null && ModelConfigurationService.Validate(model) is { } invalidModel)
        {
            return invalidModel;
        }

        var validation = await botTokenValidator.Validate(token, cancellationToken);
        if (validation.IsFailed)
        {
            return new Error(validation.Errors.First().Message);
        }

        var (telegramBotId, username) = validation.Value;
        var encryptedToken = tokenProtector.Protect(token);

        var addResult = await botRegistry.Add(telegramBotId, username, label, behaviorKey, encryptedToken, cancellationToken);
        if (addResult.IsFailed)
        {
            return addResult;
        }

        var registration = addResult.Value;
        System.Diagnostics.Activity.Current?.SetTag("bot.id", registration.Id);

        if (model is not null)
        {
            await modelConfigurationStore.Set(registration.Id, model, cancellationToken);
        }

        // Before the receiver, deliberately: a bot must never serve an update against a store that is not
        // there yet, or is behind the behavior addressing it. This is the second step that can fail after the
        // registry has been written, and it inherits the same posture as the first.
        //
        // FR-025 is satisfied inside this call rather than by a lock taken here: every store change goes
        // through IBotStoreProvider.BeginUpgrade, which holds the cross-instance advisory lock for its
        // transaction, so a registration and a fleet upgrade of the same behavior serialise against each
        // other and this bot's store cannot land on a version no script sequence produces. A second lock at
        // this level would only be the same lock, taken twice.
        var store = await storageMigrator.EnsureStore(
            registration.Id, telegramBotId, behaviorKey, behavior?.StorageScripts ?? [], cancellationToken);
        if (store.IsFailed)
        {
            await Unwind(registration.Id, cancellationToken);

            return Result.Fail<BotRegistration>(store.Errors);
        }

        var started = await TryStart(registration.Id, token, cancellationToken);
        if (started.IsFailed)
        {
            // The rows are seconds old and nothing else can be pointing at them yet, so taking them back
            // out is what keeps "registered and running, or not registered at all" true. The configuration
            // goes with the bot: leaving it would orphan a row against a bot id that no longer exists and
            // that a later registration could be handed.
            await Unwind(registration.Id, cancellationToken);

            return Result.Fail<BotRegistration>(started.Errors);
        }

        return registration;
    }

    public Task<IReadOnlyList<BotRegistration>> List(CancellationToken cancellationToken = default) =>
        botRegistry.List(cancellationToken);

    public Task<BotRegistration?> Get(long botId, CancellationToken cancellationToken = default) =>
        botRegistry.Get(botId, cancellationToken);

    public async Task<Result> Disable(long botId, CancellationToken cancellationToken = default)
    {
        System.Diagnostics.Activity.Current?.SetTag("bot.id", botId);
        var updateResult = await botRegistry.UpdateStatus(botId, BotStatus.Disabled, cancellationToken);
        if (updateResult.IsFailed)
        {
            return updateResult;
        }

        await botLifecycle.Stop(botId, cancellationToken);

        // A bot the operator took down must come back without the failure streak it went down with —
        // otherwise its first failure after being re-enabled flags it, on a count about the deployment it
        // was taken down from.
        failureCounter.Forget(botId);

        return Result.Ok();
    }

    public async Task<Result> Enable(long botId, CancellationToken cancellationToken = default)
    {
        System.Diagnostics.Activity.Current?.SetTag("bot.id", botId);

        var registration = await botRegistry.Get(botId, cancellationToken);
        var encryptedToken = await botRegistry.GetEncryptedToken(botId, cancellationToken);
        if (registration is null || encryptedToken is null)
        {
            return new Error($"Bot {botId} was not found.");
        }

        var updateResult = await botRegistry.UpdateStatus(botId, BotStatus.Active, cancellationToken);
        if (updateResult.IsFailed)
        {
            return updateResult;
        }

        // Create-or-reattach here too, through the very same path registration uses. This is what closes
        // FR-031's last sentence: an operator who destroyed this bot's store gets a fresh empty one at the
        // behavior's current version, rather than a bot that comes back up with every statement failing and
        // no mechanism to give it a store again. Reattachment is the normal case — a store is almost always
        // still there — and then this costs one catalog read.
        behaviorCatalog.TryGet(registration.BehaviorKey, out var behavior);

        var store = await storageMigrator.EnsureStore(
            botId,
            registration.TelegramBotId,
            registration.BehaviorKey,
            behavior?.StorageScripts ?? [],
            cancellationToken);
        if (store.IsFailed)
        {
            await botRegistry.UpdateStatus(botId, BotStatus.Disabled, cancellationToken);

            return Result.Fail(store.Errors);
        }

        var token = tokenProtector.Unprotect(encryptedToken);

        var started = await TryStart(botId, token, cancellationToken);
        if (started.IsFailed)
        {
            // Back to Disabled: an Active bot that is not running is the one state an operator cannot see
            // and cannot act on, because everything reports it as healthy.
            await botRegistry.UpdateStatus(botId, BotStatus.Disabled, cancellationToken);

            return started;
        }

        return Result.Ok();
    }

    public async Task<Result> RotateToken(long botId, string newToken, CancellationToken cancellationToken = default)
    {
        System.Diagnostics.Activity.Current?.SetTag("bot.id", botId);
        var registration = await botRegistry.Get(botId, cancellationToken);
        if (registration is null)
        {
            return new Error($"Bot {botId} was not found.");
        }

        var validation = await botTokenValidator.Validate(newToken, cancellationToken);
        if (validation.IsFailed)
        {
            return new Error(validation.Errors.First().Message);
        }

        var (telegramBotId, _) = validation.Value;
        var encryptedToken = tokenProtector.Protect(newToken);

        var updateResult = await botRegistry.UpdateToken(botId, telegramBotId, encryptedToken, cancellationToken);
        if (updateResult.IsFailed)
        {
            return updateResult;
        }

        // Not rolled back, unlike the two above: the operator rotated for a reason and the superseded
        // token may already be revoked, so restoring it would be restoring a credential that no longer
        // works. The new one is valid — it was just checked against Telegram — and the message says so,
        // leaving "enable it again" as the repair.
        var started = await TryStart(botId, newToken, cancellationToken);

        return started.IsFailed
            ? new Error(
                $"The new token was saved, but bot {botId}'s receiver could not be restarted: "
                + $"{started.Errors.First().Message}")
            : Result.Ok();
    }

    public async Task<Result> Remove(long botId, CancellationToken cancellationToken = default)
    {
        System.Diagnostics.Activity.Current?.SetTag("bot.id", botId);

        // Stamped BEFORE the bot row goes, because the two are related only by convention: the usage row
        // has deliberately no foreign key, so nothing would carry the removal across for us.
        //
        // And stamped rather than deleted, which is the whole asymmetry of removal here. The configuration
        // and the credential go with the bot — no encrypted key outlives its owner — while the month's
        // usage stays, so a bot retired half-way through a month still reconciles against the invoice for
        // it. The sweep clears it at the month boundary.
        await modelUsageStore.MarkBotRemoved(botId, cancellationToken);

        var removeResult = await botRegistry.Remove(botId, cancellationToken);
        if (removeResult.IsFailed)
        {
            return removeResult;
        }

        // Deleted here rather than left to the schema's cascade. The cascade is a backstop, not the
        // guarantee: it is a property of one database engine, it does nothing for the in-memory provider the
        // suite runs the real stores against, and "no encrypted provider credential outlives the bot that
        // owned it" is too important to hold only where a foreign key happens to be enforced. Both are
        // idempotent, so doing it after a cascade that already fired costs nothing.
        await modelConfigurationStore.Remove(botId, cancellationToken);
        await modelCredentialStore.RemoveForBot(botId, cancellationToken);

        // The store is DETACHED, not destroyed, and the asymmetry with the two lines above is the point: no
        // encrypted credential may outlive its bot, but a bot's data must, so a mistaken removal is
        // recoverable and re-registering the same bot against the same behavior gets it back. Destroying data
        // is an explicit, confirmed operator action and nothing else.
        await botStoreCatalog.Detach(botId, cancellationToken);

        await botLifecycle.Remove(botId, cancellationToken);

        // The three per-bot counters this bot is remembered by, dropped together: a bot registered later must
        // not inherit a failure streak, a rate allowance, or a leaked connection count from one that is gone.
        failureCounter.Forget(botId);
        modelRateLimiter.Forget(botId);
        connectionAllowance.Forget(botId);

        return Result.Ok();
    }

    /// <summary>
    /// Brings a receiver up, turning the one step that reaches Telegram into a <see cref="Result"/> its
    /// callers can undo their own work on. <see cref="IBotLifecycle"/> throws rather than returning a
    /// failure — it is the boundary where a webhook registration either happened or did not — so without
    /// this every caller's rollback would be a <c>catch</c> block, and a missed one an opaque 500 with a
    /// half-registered bot behind it.
    /// </summary>
    /// <summary>
    /// Takes back everything <see cref="Register"/> wrote, in the order that leaves nothing pointing at
    /// something gone. Shared by both post-write failure paths so neither can drift from the other.
    /// </summary>
    private async Task Unwind(long botId, CancellationToken cancellationToken)
    {
        await botLifecycle.Remove(botId, cancellationToken);
        await modelConfigurationStore.Remove(botId, cancellationToken);

        // Detach rather than destroy, even on this path: the store may be one this bot ALREADY had and was
        // only reattaching to, and a failed re-registration must not take an existing bot's data with it.
        await botStoreCatalog.Detach(botId, cancellationToken);

        await botRegistry.Remove(botId, cancellationToken);
    }

    private async Task<Result> TryStart(long botId, string token, CancellationToken cancellationToken)
    {
        try
        {
            await botLifecycle.Start(botId, token, cancellationToken);

            return Result.Ok();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The message, never the exception: a bot token is carried in the Telegram request path, and
            // an inner exception can surface the URI into a log meant to stay token-free.
            return new Error($"The bot's receiver could not be started: {exception.Message}");
        }
    }
}