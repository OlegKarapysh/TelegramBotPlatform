namespace TelegramBotPlatform.Application.Data;

/// <summary>
/// The whole of the storage policy: resolving which store a bot's statement runs against, the statement
/// deadline, the result bound, the footprint gate, the all-or-nothing unit, the classification of every
/// failure into the <see cref="DataError"/> family, and the health verdict the router later reads.
/// <para>
/// <b>Adapters do none of it.</b> An <see cref="IBotStoreProvider"/> opens connections and runs statements and
/// translates its engine's error codes into a <see cref="StoreFailureKind"/>; every decision made from that
/// is here, so swapping the engine cannot change how the platform behaves.
/// </para>
/// <para>
/// <b>Scoped to one update</b>, and it owns that update's session: disposal — which the update's DI scope
/// drives — returns the connection, rolls back any open transaction and resets the connection's identity,
/// whether the update completed, failed or was cancelled.
/// </para>
/// </summary>
public sealed class BotDataService(
    IBotStoreCatalog catalog,
    IBotStoreProvider provider,
    DataLimits limits,
    DataHealthSignal health,
    StoreConnectionAllowance allowance,
    ILogger<BotDataService> logger) : IAsyncDisposable
{
    private long? _holding;

    // No lock guards the fields below, deliberately: this service is scoped to one update, and two
    // concurrent updates for the same bot are consumed in separate scopes with separate instances. A lock
    // here would guard nothing and would deadlock a behavior that issued a statement inside its own unit.
    private BotStoreRecord? _store;
    private IBotStoreSession? _session;
    private bool _inTransaction;

    public Task<Result<DataRows>> Query(
        long botId,
        string statement,
        IReadOnlyDictionary<string, object?> values,
        CancellationToken cancellationToken) =>
        Run(
            botId,
            writes: false,
            session => session.Query(statement, values, limits.StatementTimeout, limits.MaxRows, cancellationToken),
            cancellationToken);

    public Task<Result<int>> Execute(
        long botId,
        string statement,
        IReadOnlyDictionary<string, object?> values,
        CancellationToken cancellationToken) =>
        Run(
            botId,
            writes: true,
            session => session.Execute(statement, values, limits.StatementTimeout, cancellationToken),
            cancellationToken);

    /// <summary>
    /// Runs <paramref name="work"/> inside one all-or-nothing unit. Commits when it returns success; rolls
    /// back when it returns a failure or throws — so a behavior that abandons a unit half way cannot leave
    /// half of it visible.
    /// </summary>
    public async Task<Result<T>> InTransaction<T>(
        long botId,
        Func<IBotDataUnit, Task<Result<T>>> work,
        CancellationToken cancellationToken)
    {
        var resolved = await Resolve(botId, cancellationToken);
        if (resolved.IsFailed)
        {
            return Fail<T>(resolved);
        }

        var opened = await Session(resolved.Value, cancellationToken);
        if (opened.IsFailed)
        {
            return Fail<T>(opened);
        }

        var session = opened.Value;

        try
        {
            await session.BeginTransaction(cancellationToken);
            _inTransaction = true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Fail<T>(Classify(exception, resolved.Value), resolved.Value);
        }

        try
        {
            var outcome = await work(new Unit(this, limits, resolved.Value, session, cancellationToken));

            if (outcome.IsSuccess)
            {
                await session.CommitTransaction(cancellationToken);
                health.RecordSuccess();
            }
            else
            {
                await session.RollbackTransaction(cancellationToken);
            }

            return outcome;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Includes a throw from the behavior's own callback: the unit is rolled back either way, which is
            // what "either all take effect or none do" has to mean when the caller is arbitrary code.
            await Rollback(session);

            return Fail<T>(Classify(exception, resolved.Value), resolved.Value);
        }
        finally
        {
            _inTransaction = false;
        }
    }

    /// <summary>
    /// Releases the update's session. Driven by scope disposal rather than by any call site, because FR-029
    /// has to hold when the update <em>failed</em> or was cancelled just as much as when it completed.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_session is { } session)
        {
            _session = null;

            if (_inTransaction)
            {
                await Rollback(session);
            }

            await session.DisposeAsync();
        }

        if (_holding is { } botId)
        {
            _holding = null;
            allowance.Release(botId);
        }
    }

    /// <summary>
    /// One statement, with the whole policy around it: the store resolved, the footprint gate applied to
    /// writes only, the failure classified, and the health verdict recorded exactly once.
    /// </summary>
    private async Task<Result<T>> Run<T>(
        long botId, bool writes, Func<IBotStoreSession, Task<T>> statement, CancellationToken cancellationToken)
    {
        var resolved = await Resolve(botId, cancellationToken);
        if (resolved.IsFailed)
        {
            return Fail<T>(resolved);
        }

        var store = resolved.Value;

        if (writes && Overfull(store) is { } overfull)
        {
            return Fail<T>(overfull, store);
        }

        var opened = await Session(store, cancellationToken);
        if (opened.IsFailed)
        {
            return Fail<T>(opened);
        }

        try
        {
            var value = await statement(opened.Value);
            health.RecordSuccess();

            return Result.Ok(value);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Fail<T>(Classify(exception, store), store);
        }
    }

    /// <summary>
    /// Writes are refused once the last measurement is over the limit; reads are not, so a bot that has
    /// stored too much stops growing rather than going silent.
    /// </summary>
    private DataError? Overfull(BotStoreRecord store) =>
        store.Bytes is { } bytes && bytes > limits.MaxStoreBytes
            ? new FootprintExceededError(
                $"Bot {store.BotId}'s store is over its {limits.MaxStoreBytes} byte limit; writes are refused "
                + "until it is smaller. Reads still work.",
                bytes,
                limits.MaxStoreBytes)
            : null;

    private async Task<Result<BotStoreRecord>> Resolve(long botId, CancellationToken cancellationToken)
    {
        if (_store is { } cached)
        {
            return cached;
        }

        BotStoreRecord? found;
        try
        {
            found = await catalog.ForBot(botId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Result.Fail<BotStoreRecord>(
                new DataStoreUnavailableError($"Bot {botId}'s store could not be located: {exception.Message}"));
        }

        if (found is null)
        {
            return Result.Fail<BotStoreRecord>(
                new StoreNotConfiguredError(
                    $"Bot {botId} has no store. Its behavior ships no storage scripts, so it was never given one."));
        }

        return _store = found;
    }

    /// <summary>
    /// Opens the update's session on first use. Lazy on purpose: an update that never touches storage must
    /// not take a connection out of the bot's allowance to find that out.
    /// </summary>
    private async Task<Result<IBotStoreSession>> Session(BotStoreRecord store, CancellationToken cancellationToken)
    {
        if (_session is { } existing)
        {
            return Result.Ok(existing);
        }

        var botId = store.BotId ?? 0;

        if (!allowance.TryAcquire(botId, limits.MaxConnectionsPerBot))
        {
            return Result.Fail<IBotStoreSession>(
                new ConnectionsExhaustedError(
                    $"Bot {botId} already holds its {limits.MaxConnectionsPerBot} allowed storage connections.",
                    limits.MaxConnectionsPerBot));
        }

        try
        {
            _session = await provider.OpenSession(store.SchemaName, store.RoleName, cancellationToken);
            _holding = botId;

            return Result.Ok(_session);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            allowance.Release(botId);

            return Result.Fail<IBotStoreSession>(Classify(exception, store));
        }
        catch (OperationCanceledException)
        {
            allowance.Release(botId);
            throw;
        }
    }

    private static async Task Rollback(IBotStoreSession session)
    {
        try
        {
            await session.RollbackTransaction(CancellationToken.None);
        }
        catch (Exception)
        {
            // The unit is already lost; a connection that cannot even be rolled back is about to be discarded
            // with the session. Throwing here would replace the failure the caller needs to see with this one.
        }
    }

    /// <summary>
    /// Turns whatever the adapter raised into the category a behavior acts on. The adapter has already said
    /// which <em>kind</em> of failure it was — only it knows what its engine's codes mean — and the mapping
    /// from kind to contract, along with everything that follows from it, is this layer's.
    /// </summary>
    private DataError Classify(Exception exception, BotStoreRecord store) => exception switch
    {
        StoreFailureException { Kind: StoreFailureKind.TimedOut } failure =>
            new StatementTimedOutError(
                $"The statement did not finish within {limits.StatementTimeout.TotalSeconds:0.#}s: {failure.Message}"),

        StoreFailureException { Kind: StoreFailureKind.Unavailable } failure =>
            new DataStoreUnavailableError($"The store could not be reached: {failure.Message}"),

        StoreFailureException { Kind: StoreFailureKind.Conflict } failure =>
            new WriteConflictError($"A concurrent update to the same data won: {failure.Message}"),

        StoreFailureException { Kind: StoreFailureKind.OutOfBounds } failure =>
            new OutOfBoundsError($"The statement was refused: {failure.Message}"),

        // Distinguishable from a statement that simply failed, and deliberately: this is the platform refusing
        // on the bot's behalf, so it must not count against the bot's health the way a real failure does.
        StoreFailureException { Kind: StoreFailureKind.ResultTooLarge } =>
            new ResultTooLargeError(
                $"The statement produced more than the {limits.MaxRows} rows a single result may return.",
                limits.MaxRows),

        StoreFailureException failure => new StatementFailedError(failure.Message),

        // An adapter that raised something it did not translate. Reported as a plain statement failure rather
        // than allowed to escape, because a behavior is owed a Result and the bot is owed containment.
        _ => new StatementFailedError(exception.Message)
    };

    private Result<T> Fail<T>(ResultBase resolved) => Fail<T>((DataError)resolved.Errors[0], _store);

    /// <summary>
    /// The single place a storage failure is recorded and reported, so the health verdict and the log entry
    /// cannot disagree with the error the behavior is handed — and so neither can carry a stored value, the
    /// statement text, or anything about the connection.
    /// </summary>
    private Result<T> Fail<T>(DataError error, BotStoreRecord? store)
    {
        health.RecordFailure(error);

        if (error is OutOfBoundsError)
        {
            // FR-014: an out-of-boundary attempt is recorded so an operator can see that it happened, at a
            // level that surfaces without the operator having gone looking.
            logger.LogWarning(
                "Bot {BotId} (behavior {BehaviorKey}) attempted a statement outside its own store: {Reason}",
                store?.BotId, store?.BehaviorKey, error.Message);
        }
        else
        {
            logger.LogWarning(
                "Storage failure for bot {BotId} (behavior {BehaviorKey}): {Failure} — {Reason}",
                store?.BotId, store?.BehaviorKey, error.GetType().Name, error.Message);
        }

        return Result.Fail<T>(error);
    }

    /// <summary>
    /// The statements inside one unit. Holds the already-open session rather than resolving its own, so every
    /// statement in the unit is on the connection the transaction belongs to.
    /// </summary>
    private sealed class Unit(
        BotDataService owner,
        DataLimits limits,
        BotStoreRecord store,
        IBotStoreSession session,
        CancellationToken unitCancellation)
        : IBotDataUnit
    {
        public async Task<Result<DataRows>> Query(
            string statement, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
        {
            try
            {
                return Result.Ok(
                    await session.Query(
                        statement, values, limits.StatementTimeout, limits.MaxRows, Token(cancellationToken)));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return Result.Fail<DataRows>(owner.Classify(exception, store));
            }
        }

        public async Task<Result<int>> Execute(
            string statement, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
        {
            if (owner.Overfull(store) is { } overfull)
            {
                return Result.Fail<int>(overfull);
            }

            try
            {
                return Result.Ok(
                    await session.Execute(statement, values, limits.StatementTimeout, Token(cancellationToken)));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return Result.Fail<int>(owner.Classify(exception, store));
            }
        }

        // The unit's own token still wins: a behavior that passes CancellationToken.None to a statement
        // inside a unit must not outlive the update the unit belongs to.
        private CancellationToken Token(CancellationToken caller) =>
            caller.CanBeCanceled ? caller : unitCancellation;
    }
}