namespace TelegramBotPlatform.Persistence.Configurations;

public static class ServiceInstaller
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddPlatformPersistence()
        {
            services.ConfigurePersistenceOptions();

            services.AddDbContext<PlatformDbContext>((serviceProvider, options) =>
            {
                var persistenceOptions = serviceProvider.GetRequiredService<IOptions<PersistenceOptions>>().Value;
                // Retry on transient failures so the app tolerates the DB not being ready yet
                // (e.g. after a reboot, when restart policies bring containers up out of order)
                // and brief Postgres restarts.
                options.UseNpgsql(persistenceOptions.ConnectionString, npgsql => npgsql.EnableRetryOnFailure());
            });

            // Expose the context as a base DbContext too, so the host's `migrate` command can
            // discover and migrate every registered context via GetServices<DbContext>().
            services.AddScoped<DbContext>(serviceProvider => serviceProvider.GetRequiredService<PlatformDbContext>());

            services.AddScoped<IBotRegistry, PostgresBotRegistry>();
            services.AddScoped<IModelConfigurationStore, PostgresModelConfigurationStore>();
            services.AddScoped<IModelUsageStore, PostgresModelUsageStore>();
            services.AddScoped<IBotStoreCatalog, PostgresBotStoreCatalog>();

            return services;
        }

        public IServiceCollection ConfigurePersistenceOptions()
        {
            services.AddOptions<PersistenceOptions>()
                .BindConfiguration(PersistenceOptions.SectionName)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            return services;
        }
    }
}