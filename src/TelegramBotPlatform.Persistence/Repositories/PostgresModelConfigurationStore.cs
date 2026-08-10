namespace TelegramBotPlatform.Persistence.Repositories;

/// <summary>
/// The bot-model configuration store over Postgres. Pure persistence, like
/// <see cref="PostgresBotRegistry"/> — structural validation belongs to the caller.
/// </summary>
public sealed class PostgresModelConfigurationStore(PlatformDbContext dbContext) : IModelConfigurationStore
{
    public async Task<BotModelConfiguration?> Get(long botId, CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.BotModelConfigurations
            .AsNoTracking()
            .SingleOrDefaultAsync(configuration => configuration.BotId == botId, cancellationToken);

        return entity is null ? null : ToDto(entity);
    }

    // Read-modify-write, so it is run through ConcurrentWrite for the same reason the credential store is:
    // an operator replacing a bot's configuration while another request removes it changes the row between
    // the read and the save, and the caller is owed the end state it asked for rather than a 500.
    public Task<BotModelConfiguration> Set(
        long botId, BotModelSettings settings, CancellationToken cancellationToken = default) =>
        ConcurrentWrite.Run(
            async token =>
            {
                var now = DateTime.UtcNow;
                var entity = await dbContext.BotModelConfigurations.FindAsync([botId], token);

                if (entity is null)
                {
                    entity = new BotModelConfigurationEntity { BotId = botId, Model = settings.Model, CreatedAt = now };
                    dbContext.BotModelConfigurations.Add(entity);
                }

                // Every field is assigned, nulls included: this replaces the configuration rather than patching
                // it, so a limit the operator dropped from the request has to actually be cleared here —
                // otherwise it would linger and keep overriding the platform default nobody asked it to override.
                entity.Model = settings.Model;
                entity.SystemPrompt = settings.SystemPrompt;
                entity.Temperature = settings.Temperature;
                entity.TopP = settings.TopP;
                entity.RequestsPerMinute = settings.RequestsPerMinute;
                entity.ContextCharacterLimit = settings.ContextCharacterLimit;
                entity.AnswerCharacterLimit = settings.AnswerCharacterLimit;
                entity.AttemptTimeout = settings.AttemptTimeout;
                entity.TotalBudget = settings.TotalBudget;
                entity.MaxRetries = settings.MaxRetries;
                entity.UpdatedAt = now;

                await dbContext.SaveChangesAsync(token);

                return ToDto(entity);
            },
            cancellationToken);

    public Task<bool> Remove(long botId, CancellationToken cancellationToken = default) =>
        ConcurrentWrite.Run(
            async token =>
            {
                var entity = await dbContext.BotModelConfigurations.FindAsync([botId], token);
                if (entity is null)
                {
                    return false;
                }

                dbContext.BotModelConfigurations.Remove(entity);
                await dbContext.SaveChangesAsync(token);

                return true;
            },
            cancellationToken);

    private static BotModelConfiguration ToDto(BotModelConfigurationEntity entity) => new(
        entity.BotId,
        new BotModelSettings(
            entity.Model,
            entity.SystemPrompt,
            entity.Temperature,
            entity.TopP,
            entity.RequestsPerMinute,
            entity.ContextCharacterLimit,
            entity.AnswerCharacterLimit,
            entity.AttemptTimeout,
            entity.TotalBudget,
            entity.MaxRetries),
        entity.CreatedAt,
        entity.UpdatedAt);
}