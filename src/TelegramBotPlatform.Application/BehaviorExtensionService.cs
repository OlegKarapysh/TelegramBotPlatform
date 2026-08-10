namespace TelegramBotPlatform.Application;

/// <summary>
/// Reads the registered bots. A delegate rather than <c>IBotRegistry</c> itself because the registry is
/// scoped (it wraps a DbContext) while this service is a singleton — the composition root supplies a
/// callback that opens a scope per query, which keeps the captive-dependency problem out of here.
/// </summary>
public delegate Task<IReadOnlyList<BotRegistration>> ListRegisteredBots(CancellationToken cancellationToken);

/// <summary>
/// Carries the stores of every bot assigned to the given behaviors to those behaviors' current versions.
/// A delegate for the same reason <see cref="ListRegisteredBots"/> is one: the migrator is scoped and this
/// service is a singleton, so the composition root opens a scope per upgrade.
/// </summary>
public delegate Task<Result<UpgradeOutcome>> UpgradeBotStores(
    IReadOnlyDictionary<string, IReadOnlyList<StorageScript>> behaviors,
    IReadOnlyList<BotRegistration> bots,
    CancellationToken cancellationToken);

/// <summary>
/// The outcome of storing a package: the name it was stored under, the behavior keys it contributed, and what
/// the replacement did to the fleet's stores.
/// <para>
/// The name is returned rather than left for the caller to re-derive, because it is the <em>validated</em>
/// one — a client may supply a path or padded name, and only this service knows what was actually stored.
/// </para>
/// <para>
/// The three storage counts default to zero and stay there for <see cref="BehaviorExtensionService.Upload"/>:
/// upload makes a behavior available and never creates a store. Only a replacement touches stores.
/// </para>
/// </summary>
/// <param name="PackageName">The validated name the package is stored under, e.g. <c>Reverse.dll</c>.</param>
/// <param name="BehaviorKeys">The keys now registered from this package.</param>
/// <param name="StoresUpgraded">Existing stores carried to a higher version.</param>
/// <param name="StoresCreated">
/// Stores built from version 1 for assigned bots that had none — a behavior whose earlier version shipped no
/// scripts becoming stateful, which is why this is reported separately rather than folded into the first.
/// </param>
/// <param name="Version">The highest script version this package ships, or 0 when it carries no scripts.</param>
public sealed record ExtensionApplied(
    string PackageName,
    IReadOnlyList<string> BehaviorKeys,
    int StoresUpgraded = 0,
    int StoresCreated = 0,
    int Version = 0);

/// <summary>
/// Owns the lifecycle of operator-supplied behavior extensions: restoring them from durable storage at
/// startup, and adding, replacing, and removing them on a running platform.
/// <para>
/// A singleton — it holds the loaded-package handles and serialises every mutation, so a package's bytes,
/// its registered behaviors, and its reported status never disagree. Depends only on interfaces, which is
/// what lets the whole lifecycle be tested against fakes with no disk, network, or database.
/// </para>
/// </summary>
public sealed class BehaviorExtensionService(
    IExtensionStore store,
    IExtensionLoader loader,
    IBehaviorCatalog catalog,
    ListRegisteredBots listRegisteredBots,
    UpgradeBotStores upgradeBotStores,
    long maxPackageBytes,
    ILogger<BehaviorExtensionService> logger)
{
    private readonly SemaphoreSlim _semaphoreSlim = new(1, 1);
    private readonly Dictionary<string, ILoadedExtension> _loaded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ExtensionPackageStatus> _statuses = new(StringComparer.Ordinal);

    /// <summary>Every package in the store and what became of it — including the ones that failed to load.</summary>
    public IReadOnlyList<ExtensionPackageStatus> Packages
    {
        get
        {
            lock (_statuses)
            {
                return _statuses.Values.OrderBy(status => status.PackageName, StringComparer.Ordinal).ToArray();
            }
        }
    }

    /// <summary>
    /// Loads and registers every stored package. Called once, before the platform starts serving, so no
    /// update can reach a behavior that has not been restored yet.
    /// <para>
    /// Reading the store is retried against a bounded budget to ride out a transient failure; exhausting it
    /// fails, and the caller turns that into a startup abort rather than serving an incomplete catalog. The
    /// budget is a single deadline shared by the listing and every package read, because one outage is what
    /// they would all be waiting on — per-call budgets would multiply the startup delay by the package
    /// count. A single package that will not load is a different matter: it is recorded and skipped.
    /// </para>
    /// </summary>
    public async Task<Result> RestoreAll(TimeSpan retryBudget, CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.UtcNow + retryBudget;

        var listed = await WithRetry(() => store.List(cancellationToken), deadline, cancellationToken);
        if (listed.IsFailed)
        {
            return Result.Fail(listed.Errors);
        }

        await _semaphoreSlim.WaitAsync(cancellationToken);
        try
        {
            foreach (var storedName in listed.Value)
            {
                // The store's contents are not necessarily only what this platform put there, and a name is
                // about to become a file path. Everything on the way in is validated; so is everything on
                // the way back out — but strictly, since a name tidied up here would no longer address the
                // object the store actually holds.
                var name = ExtensionPackageName.ValidateStored(storedName);
                if (name.IsFailed)
                {
                    RecordFailure(storedName, name.Errors[0].Message);
                    continue;
                }

                var read = await WithRetry(() => store.Read(name.Value, cancellationToken), deadline, cancellationToken);
                if (read.IsFailed)
                {
                    RecordFailure(name.Value, read.Errors[0].Message);
                    continue;
                }

                var applied = Apply(name.Value, read.Value);
                if (applied.IsFailed)
                {
                    RecordFailure(name.Value, applied.Errors[0].Message);
                }
            }
        }
        finally
        {
            _semaphoreSlim.Release();
        }

        return Result.Ok();
    }

    /// <summary>Stores a new package and registers its behaviors. Never overwrites an existing one.</summary>
    public async Task<Result<ExtensionApplied>> Upload(
        string packageName, Stream content, CancellationToken cancellationToken = default)
    {
        var name = ExtensionPackageName.Validate(packageName);
        if (name.IsFailed)
        {
            return Result.Fail<ExtensionApplied>(name.Errors);
        }

        await _semaphoreSlim.WaitAsync(cancellationToken);
        try
        {
            var listed = await store.List(cancellationToken);
            if (listed.IsFailed)
            {
                return Result.Fail<ExtensionApplied>(listed.Errors);
            }

            if (listed.Value.Contains(name.Value, StringComparer.Ordinal))
            {
                return new ExtensionConflictError($"A behavior extension named \"{name.Value}\" already exists.");
            }

            return await WriteLoadAndRegister(name.Value, content, cancellationToken);
        }
        finally
        {
            _semaphoreSlim.Release();
        }
    }

    /// <summary>
    /// Replaces a stored package with a new build, hot-swapping its behaviors. Refused if the new build
    /// drops a behavior a registered bot still uses; on any failure the previous package stays stored,
    /// registered, and running.
    /// </summary>
    public async Task<Result<ExtensionApplied>> Replace(
        string packageName, Stream content, CancellationToken cancellationToken = default)
    {
        var name = ExtensionPackageName.Validate(packageName);
        if (name.IsFailed)
        {
            return Result.Fail<ExtensionApplied>(name.Errors);
        }

        await _semaphoreSlim.WaitAsync(cancellationToken);
        try
        {
            var listed = await store.List(cancellationToken);
            if (listed.IsFailed)
            {
                return Result.Fail<ExtensionApplied>(listed.Errors);
            }

            if (!listed.Value.Contains(name.Value, StringComparer.Ordinal))
            {
                return new PackageNotFoundError($"Behavior extension \"{name.Value}\" was not found.");
            }

            // Load the new build BEFORE touching anything, so a broken replacement costs nothing.
            var buffered = await Buffer(content, cancellationToken);
            if (buffered.IsFailed)
            {
                return Result.Fail<ExtensionApplied>(buffered.Errors);
            }

            var loadedNew = loader.Load(name.Value, buffered.Value);
            if (loadedNew.IsFailed)
            {
                return Result.Fail<ExtensionApplied>(loadedNew.Errors);
            }

            var sequences = ValidateSequences(loadedNew.Value.Behaviors);
            if (sequences.IsFailed)
            {
                loadedNew.Value.Dispose();
                return Result.Fail<ExtensionApplied>(sequences.Errors);
            }

            var source = BehaviorSource.Extension(name.Value);
            var newKeys = loadedNew.Value.Behaviors.Select(behavior => behavior.Key).ToArray();

            var disappearing = catalog.KeysFromSource(source).Except(newKeys, StringComparer.Ordinal).ToArray();
            var inUse = await FindBotsUsing(disappearing, cancellationToken);
            if (inUse.Count > 0)
            {
                loadedNew.Value.Dispose();
                return InUseError(disappearing, inUse);
            }

            // The stores move BEFORE the catalog does, so a refusal leaves the previous package serving against
            // stores it still understands (FR-019). The upgrade is one transaction, so "refused" means every
            // store is untouched rather than some subset needing to be put back.
            //
            // Deliberately not atomic with the store.Write below, and it cannot be: scripts are forward-only,
            // so a committed upgrade has no undo. If the write fails after a successful upgrade the previous
            // build serves against a newer schema, which additive scripts make harmless — the old code simply
            // does not use what it does not know about.
            var upgrade = await UpgradeStores(sequences.Value, cancellationToken);
            if (upgrade.IsFailed)
            {
                loadedNew.Value.Dispose();
                return Result.Fail<ExtensionApplied>(upgrade.Errors);
            }

            var registered = catalog.ReplaceSource(source, loadedNew.Value.Behaviors);
            if (registered.IsFailed)
            {
                loadedNew.Value.Dispose();
                return Result.Fail<ExtensionApplied>(registered.Errors);
            }

            var written = await store.Write(name.Value, new MemoryStream(buffered.Value), overwrite: true, cancellationToken);
            if (written.IsFailed)
            {
                // Put the catalog back the way it was — the stored bytes never changed, so restoring the
                // previous behaviors leaves no trace of the attempt.
                RollBackTo(source, name.Value);
                loadedNew.Value.Dispose();

                return Result.Fail<ExtensionApplied>(written.Errors);
            }

            Swap(name.Value, loadedNew.Value, newKeys);

            logger.LogInformation(
                "Replaced behavior extension {Package}; behaviors now {Keys}. "
                + "Stores upgraded {Upgraded}, created {Created}, at storage version {Version}.",
                name.Value,
                string.Join(", ", newKeys),
                upgrade.Value.StoresUpgraded,
                upgrade.Value.StoresCreated,
                HighestVersion(sequences.Value));

            return Result.Ok(new ExtensionApplied(
                name.Value,
                newKeys,
                upgrade.Value.StoresUpgraded,
                upgrade.Value.StoresCreated,
                HighestVersion(sequences.Value)));
        }
        finally
        {
            _semaphoreSlim.Release();
        }
    }

    /// <summary>
    /// Removes a stored package and unregisters its behaviors. Refused while a registered bot — including
    /// a disabled one, which can be re-enabled — is still assigned to one of them.
    /// </summary>
    public async Task<Result> Remove(string packageName, CancellationToken cancellationToken = default)
    {
        var name = ExtensionPackageName.Validate(packageName);
        if (name.IsFailed)
        {
            return Result.Fail(name.Errors);
        }

        await _semaphoreSlim.WaitAsync(cancellationToken);
        try
        {
            var listed = await store.List(cancellationToken);
            if (listed.IsFailed)
            {
                return Result.Fail(listed.Errors);
            }

            if (!listed.Value.Contains(name.Value, StringComparer.Ordinal))
            {
                return new PackageNotFoundError($"Behavior extension \"{name.Value}\" was not found.");
            }

            var source = BehaviorSource.Extension(name.Value);
            var keys = catalog.KeysFromSource(source);

            var inUse = await FindBotsUsing(keys, cancellationToken);
            if (inUse.Count > 0)
            {
                return InUseError(keys, inUse);
            }

            var deleted = await store.Delete(name.Value, cancellationToken);
            if (deleted.IsFailed)
            {
                return deleted;
            }

            catalog.RemoveSource(source);
            Forget(name.Value);

            logger.LogInformation("Removed behavior extension {Package}.", name.Value);

            return Result.Ok();
        }
        finally
        {
            _semaphoreSlim.Release();
        }
    }

    /// <summary>Bots assigned to any of <paramref name="keys"/>, as ids — empty when the keys are free.</summary>
    private async Task<IReadOnlyList<long>> FindBotsUsing(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
        {
            return [];
        }

        var registrations = await listRegisteredBots(cancellationToken);

        return registrations
            .Where(registration => keys.Contains(registration.BehaviorKey, StringComparer.Ordinal))
            .Select(registration => registration.Id)
            .Order()
            .ToArray();
    }

    private static BehaviorInUseError InUseError(IReadOnlyList<string> keys, IReadOnlyList<long> botIds) =>
        new(
            $"Behavior(s) {string.Join(", ", keys.Select(key => $"\"{key}\""))} "
            + $"are still assigned to bot(s) {string.Join(", ", botIds)}.",
            botIds);

    /// <summary>
    /// Writes, loads, and registers a package that is not in the store yet, undoing the write if anything
    /// downstream rejects it. Create-only by design — replacing a stored package needs the load to happen
    /// before the write, so <see cref="Replace"/> sequences it itself.
    /// </summary>
    private async Task<Result<ExtensionApplied>> WriteLoadAndRegister(
        string packageName, Stream content, CancellationToken cancellationToken)
    {
        var buffered = await Buffer(content, cancellationToken);
        if (buffered.IsFailed)
        {
            return Result.Fail<ExtensionApplied>(buffered.Errors);
        }

        var written = await store.Write(packageName, new MemoryStream(buffered.Value), overwrite: false, cancellationToken);
        if (written.IsFailed)
        {
            return Result.Fail<ExtensionApplied>(written.Errors);
        }

        var applied = Apply(packageName, buffered.Value);
        if (applied.IsFailed)
        {
            // Any rejection past the write deletes the package, so a bad or colliding upload never lingers
            // to fail again on every subsequent startup.
            await store.Delete(packageName, cancellationToken);

            return Result.Fail<ExtensionApplied>(applied.Errors);
        }

        logger.LogInformation(
            "Loaded behavior extension {Package}; behaviors {Keys}.", packageName, string.Join(", ", applied.Value));

        return Result.Ok(new ExtensionApplied(packageName, applied.Value));
    }

    /// <summary>
    /// Runs the fleet upgrade for the behaviors in a package, listing the bots it needs itself.
    /// Short-circuited when the package carries no scripts at all, so a scriptless replacement is not slowed
    /// by opening a transaction and taking the cross-instance lock (User Story 4 scenario 5).
    /// </summary>
    private async Task<Result<UpgradeOutcome>> UpgradeStores(
        Dictionary<string, IReadOnlyList<StorageScript>> sequences, CancellationToken cancellationToken)
    {
        if (sequences.Count == 0)
        {
            return UpgradeOutcome.Nothing;
        }

        var bots = await listRegisteredBots(cancellationToken);

        return await upgradeBotStores(sequences, bots, cancellationToken);
    }

    /// <summary>
    /// Validates every behavior's script sequence, returning the ones that carry scripts. Called on every path
    /// that loads a package — upload, replace and restore-at-startup — because a sequence with a gap, a
    /// duplicate or an empty script must never become available to be registered against (FR-016).
    /// </summary>
    private static Result<Dictionary<string, IReadOnlyList<StorageScript>>> ValidateSequences(
        IReadOnlyList<IBotBehavior> behaviors)
    {
        var sequences = new Dictionary<string, IReadOnlyList<StorageScript>>(StringComparer.Ordinal);

        foreach (var behavior in behaviors)
        {
            var validated = ScriptSequence.Validate(behavior.StorageScripts);
            if (validated.IsFailed)
            {
                return Result.Fail<Dictionary<string, IReadOnlyList<StorageScript>>>(
                    new InvalidScriptSequenceError(
                        $"Behavior \"{behavior.Key}\" ships an invalid storage script sequence. "
                        + validated.Errors[0].Message));
            }

            if (validated.Value.Count > 0)
            {
                sequences[behavior.Key] = validated.Value;
            }
        }

        return sequences;
    }

    private static int HighestVersion(Dictionary<string, IReadOnlyList<StorageScript>> sequences) =>
        sequences.Count == 0 ? 0 : sequences.Values.Max(scripts => scripts[^1].Version);

    /// <summary>Loads bytes and registers the result, replacing whatever that package previously contributed.</summary>
    private Result<IReadOnlyList<string>> Apply(string packageName, byte[] content)
    {
        var loaded = loader.Load(packageName, content);
        if (loaded.IsFailed)
        {
            return Result.Fail<IReadOnlyList<string>>(loaded.Errors);
        }

        var sequences = ValidateSequences(loaded.Value.Behaviors);
        if (sequences.IsFailed)
        {
            loaded.Value.Dispose();

            return Result.Fail<IReadOnlyList<string>>(sequences.Errors);
        }

        var source = BehaviorSource.Extension(packageName);

        var registered = catalog.ReplaceSource(source, loaded.Value.Behaviors);
        if (registered.IsFailed)
        {
            loaded.Value.Dispose();

            return Result.Fail<IReadOnlyList<string>>(registered.Errors);
        }

        var keys = loaded.Value.Behaviors.Select(behavior => behavior.Key).ToArray();
        Swap(packageName, loaded.Value, keys);

        return Result.Ok<IReadOnlyList<string>>(keys);
    }

    /// <summary>Installs the new handle and disposes the one it supersedes, so nothing is left holding an assembly.</summary>
    private void Swap(string packageName, ILoadedExtension loaded, IReadOnlyList<string> keys)
    {
        if (_loaded.Remove(packageName, out var superseded))
        {
            superseded.Dispose();
        }

        _loaded[packageName] = loaded;

        lock (_statuses)
        {
            _statuses[packageName] = new ExtensionPackageStatus(packageName, Loaded: true, keys, Error: null);
        }
    }

    private void RollBackTo(string source, string packageName) =>
        catalog.ReplaceSource(
            source,
            _loaded.TryGetValue(packageName, out var previous) ? previous.Behaviors : []);

    private void Forget(string packageName)
    {
        if (_loaded.Remove(packageName, out var removed))
        {
            removed.Dispose();
        }

        lock (_statuses)
        {
            _statuses.Remove(packageName);
        }
    }

    private void RecordFailure(string packageName, string reason)
    {
        logger.LogError("Failed to restore behavior extension {Package}: {Error}", packageName, reason);

        lock (_statuses)
        {
            _statuses[packageName] = new ExtensionPackageStatus(packageName, Loaded: false, [], reason);
        }
    }

    /// <summary>
    /// Runs a store operation, retrying with exponential backoff until the shared deadline passes. Only a
    /// <see cref="StoreUnavailableError"/> is retried: an outage may clear, whereas a package that is not
    /// there will not appear, and a listing that succeeded but came back empty is a normal start.
    /// </summary>
    private async Task<Result<T>> WithRetry<T>(
        Func<Task<Result<T>>> operation, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromSeconds(1);

        while (true)
        {
            var result = await operation();
            if (result.IsSuccess || result.Errors[0] is not StoreUnavailableError)
            {
                return result;
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return result;
            }

            logger.LogWarning(
                "Could not read the behavior extension store ({Error}); retrying for up to {Remaining:0.#}s.",
                result.Errors[0].Message,
                remaining.TotalSeconds);

            await Task.Delay(delay < remaining ? delay : remaining, cancellationToken);
            delay *= 2;
        }
    }

    /// <summary>
    /// Buffers the upload, refusing anything over the configured ceiling. The endpoint already rejects on
    /// the declared content length; this is the backstop that makes the limit a property of the operation
    /// rather than of one call site, and it stops reading as soon as the ceiling is passed — an oversized
    /// package never sits in memory in full.
    /// </summary>
    private async Task<Result<byte[]>> Buffer(Stream content, CancellationToken cancellationToken)
    {
        if (content.CanSeek && content.Length > maxPackageBytes)
        {
            return TooLarge();
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];

        while (true)
        {
            var read = await content.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > maxPackageBytes)
            {
                return TooLarge();
            }

            buffer.Write(chunk, 0, read);
        }

        return Result.Ok(buffer.ToArray());
    }

    // Invariant, to match the phrasing the endpoint uses when it rejects on the declared length — the same
    // limit reported two different ways depending on the server's locale would just look like a bug.
    private Error TooLarge() =>
        new(string.Create(
            CultureInfo.InvariantCulture, $"The package exceeds the {maxPackageBytes / (1024d * 1024d):0.#} MB limit."));
}