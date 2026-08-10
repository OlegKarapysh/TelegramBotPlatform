using System.Linq.Expressions;

namespace TelegramBotPlatform.Persistence.Repositories;

/// <summary>
/// The bot store index over Postgres. Pure persistence, like <see cref="PostgresBotRegistry"/> — it knows
/// where stores are, never what is in them.
/// </summary>
public sealed class PostgresBotStoreCatalog(PlatformDbContext dbContext) : IBotStoreCatalog
{
    public async Task<IReadOnlyList<BotStoreRecord>> List(CancellationToken cancellationToken = default)
    {
        var entities = await dbContext.BotStores
            .AsNoTracking()
            .OrderBy(store => store.Id)
            .ToListAsync(cancellationToken);

        return entities.Select(ToDto).ToArray();
    }

    public async Task<BotStoreRecord?> ForBot(long botId, CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.BotStores
            .AsNoTracking()
            .SingleOrDefaultAsync(store => store.BotId == botId, cancellationToken);

        return entity is null ? null : ToDto(entity);
    }

    public async Task<BotStoreRecord?> Find(
        long telegramBotId, string behaviorKey, CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.BotStores
            .AsNoTracking()
            .SingleOrDefaultAsync(
                store => store.TelegramBotId == telegramBotId && store.BehaviorKey == behaviorKey,
                cancellationToken);

        return entity is null ? null : ToDto(entity);
    }

    public async Task<BotStoreRecord> Add(
        long telegramBotId,
        string behaviorKey,
        long botId,
        string schemaName,
        string roleName,
        CancellationToken cancellationToken = default)
    {
        var entity = new BotStoreEntity
        {
            TelegramBotId = telegramBotId,
            BehaviorKey = behaviorKey,
            BotId = botId,
            SchemaName = schemaName,
            RoleName = roleName,
            Version = 0,
            CreatedAt = DateTime.UtcNow
        };

        dbContext.BotStores.Add(entity);
        await dbContext.SaveChangesAsync(cancellationToken);

        return ToDto(entity);
    }

    public Task Attach(long storeId, long botId, CancellationToken cancellationToken = default) =>
        Update(store => store.Id == storeId, store => store.BotId = botId, cancellationToken);

    public Task Detach(long botId, CancellationToken cancellationToken = default) =>
        Update(store => store.BotId == botId, store => store.BotId = null, cancellationToken);

    public Task SetVersion(long storeId, int version, CancellationToken cancellationToken = default) =>
        Update(store => store.Id == storeId, store => store.Version = version, cancellationToken);

    public Task SetFootprint(
        long storeId, long bytes, DateTime measuredAt, CancellationToken cancellationToken = default) =>
        Update(
            store => store.Id == storeId,
            store =>
            {
                store.Bytes = bytes;
                store.MeasuredAt = measuredAt;
            },
            cancellationToken);

    public Task Remove(long storeId, CancellationToken cancellationToken = default) =>
        ConcurrentWrite.Run(
            async token =>
            {
                var entity = await dbContext.BotStores.FindAsync([storeId], token);
                if (entity is null)
                {
                    return false;
                }

                dbContext.BotStores.Remove(entity);
                await dbContext.SaveChangesAsync(token);

                return true;
            },
            cancellationToken);

    // Every mutation here is a read-modify-write on a row an operator request and a background sweep can
    // both be touching, so they all go through ConcurrentWrite for the reason the model stores do: the
    // caller is owed the end state it asked for, not a 500 because a footprint measurement landed first.
    private Task Update(
        Expression<Func<BotStoreEntity, bool>> match,
        Action<BotStoreEntity> change,
        CancellationToken cancellationToken) =>
        ConcurrentWrite.Run(
            async token =>
            {
                var entity = await dbContext.BotStores.SingleOrDefaultAsync(match, token);
                if (entity is null)
                {
                    return false;
                }

                change(entity);
                await dbContext.SaveChangesAsync(token);

                return true;
            },
            cancellationToken);

    private static BotStoreRecord ToDto(BotStoreEntity entity) => new(
        entity.Id,
        entity.TelegramBotId,
        entity.BehaviorKey,
        entity.BotId,
        entity.SchemaName,
        entity.RoleName,
        entity.Version,
        entity.Bytes,
        entity.MeasuredAt);
}