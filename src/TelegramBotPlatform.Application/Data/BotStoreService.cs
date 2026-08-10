namespace TelegramBotPlatform.Application.Data;

/// <summary>
/// What was destroyed, reported back because this is the last moment anyone can see it.
/// </summary>
/// <param name="BotId">The registration that owned the store, or null if it was already orphaned.</param>
/// <param name="Bytes">The footprint as of the last sweep, or null if it was never measured.</param>
public sealed record DestroyedStore(long? BotId, long TelegramBotId, string BehaviorKey, long? Bytes);

/// <summary>
/// The operator's view of bot stores, and the one action that destroys data (FR-031).
/// <para>
/// Listing reads only the catalog, never a store, so its cost is flat in the number of stores (SC-012) and
/// there is no shape in which a stored value could reach the response.
/// </para>
/// <para>
/// The policy lives here rather than in the endpoint for the usual reason: "refused while the bot is enabled"
/// is a rule about the platform, not about HTTP, and it is the same rule whatever surface asks.
/// </para>
/// </summary>
public sealed class BotStoreService(
    IBotStoreCatalog catalog,
    IBotStoreProvider provider,
    IBotRegistry botRegistry,
    ILogger<BotStoreService> logger)
{
    public async Task<Result<IReadOnlyList<BotStoreRecord>>> List(CancellationToken cancellationToken = default)
    {
        try
        {
            return Result.Ok(await catalog.List(cancellationToken));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new DataStoreUnavailableError($"The bot store index could not be read: {exception.Message}");
        }
    }

    /// <summary>
    /// Destroys one bot's store: drops the schema and the role, then forgets the catalog row. Irreversible,
    /// and refused while the bot is enabled — a serving bot whose every statement suddenly fails has no way
    /// back, whereas a disabled one is given a fresh empty store the moment it is enabled again.
    /// </summary>
    public async Task<Result<DestroyedStore>> Destroy(long botId, CancellationToken cancellationToken = default)
    {
        try
        {
            var store = await Locate(botId, cancellationToken);
            if (store is null)
            {
                return new StoreNotFoundError($"No bot store was found for bot {botId}.");
            }

            if (store.BotId is { } owner)
            {
                var registration = await botRegistry.Get(owner, cancellationToken);

                // Failing counts as enabled: the bot is still running and still receiving updates, and taking
                // its data away mid-flight is the case this refusal exists for.
                if (registration is { Status: not BotStatus.Disabled })
                {
                    return new StoreInUseError(
                        $"Bot {owner} is enabled, so its store cannot be destroyed. Disable the bot first.",
                        owner);
                }
            }

            await using (var session = await provider.BeginUpgrade(cancellationToken))
            {
                await session.DropStore(store.SchemaName, store.RoleName, cancellationToken);
                await session.Commit(cancellationToken);
            }

            // After the drop, deliberately: a row pointing at a schema that is gone is recoverable — the next
            // enable rebuilds it — whereas a schema no row points at is unreachable and unmeasured.
            await catalog.Remove(store.Id, cancellationToken);

            logger.LogWarning(
                "Destroyed the store for bot {BotId} (Telegram {TelegramBotId}, behavior {BehaviorKey}) "
                + "on an explicit operator request.",
                store.BotId,
                store.TelegramBotId,
                store.BehaviorKey);

            return new DestroyedStore(store.BotId, store.TelegramBotId, store.BehaviorKey, store.Bytes);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new DataStoreUnavailableError($"Bot {botId}'s store could not be destroyed: {exception.Message}");
        }
    }

    /// <summary>
    /// Resolves the route's <c>botId</c> to a store, live registration first.
    /// <para>
    /// The fallback is what makes an <b>orphaned</b> store reclaimable at all: removing a bot deletes its
    /// registry row, so the only identity its store still carries is Telegram's. A live registration always
    /// wins, so the fallback can never redirect a destroy away from the store the operator meant.
    /// </para>
    /// </summary>
    private async Task<BotStoreRecord?> Locate(long botId, CancellationToken cancellationToken)
    {
        var live = await catalog.ForBot(botId, cancellationToken);
        if (live is not null)
        {
            return live;
        }

        var all = await catalog.List(cancellationToken);

        return all.FirstOrDefault(store => store.Orphaned && store.TelegramBotId == botId);
    }
}