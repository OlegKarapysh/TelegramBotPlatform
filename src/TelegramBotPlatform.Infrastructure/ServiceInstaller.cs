namespace TelegramBotPlatform.Infrastructure;

public static class ServiceInstaller
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddPlatformModule()
        {
            services.ConfigurePlatformOptions();

            services.AddPlatformPersistence();

            services.AddDataProtection()
                .PersistKeysToDbContext<PlatformDbContext>();
            services.AddSingleton<ITokenProtector, DataProtectionTokenProtector>();

            services.AddHttpClient();
            services.AddTelegramHttpClients();
            services.AddSingleton<IBotClientRegistry, BotClientRegistry>();
            services.AddSingleton<IBotTokenValidator, TelegramBotTokenValidator>();

            // Scoped so it resolves the CURRENT message's bot — see BotContextAccessor/BotScopeFilter.
            // A command handler that injects ITelegramBotClient gets that bot's client for free; this
            // registration is what makes that injection resolve to the correct bot.
            services.AddScoped<BotContextAccessor>();
            services.AddScoped<IBotContext>(serviceProvider => serviceProvider.GetRequiredService<BotContextAccessor>());
            services.AddScoped<ITelegramBotClient>(serviceProvider =>
                serviceProvider.GetRequiredService<IBotClientRegistry>()
                    .Get(serviceProvider.GetRequiredService<IBotContext>().BotId));

            services.AddSingleton<IBehaviorCatalog, BehaviorCatalog>();
            services.AddScoped<BotRegistrationService>();
            // The tracker is scoped because it reads and writes the scoped registry, and every update is
            // consumed in its own scope. Its counts therefore cannot live on it — see BotFailureCounter.
            services.AddSingleton<BotFailureCounter>();
            services.AddScoped<BotHealthTracker>();

            services.AddSingleton<WebhookSecretProvider>();
            services.AddSingleton<PollingBotReceiver>();
            services.AddScoped<WebhookBotReceiver>();

            services.AddSingleton<BotSupervisor>();
            services.AddSingleton<IBotLifecycle>(serviceProvider => serviceProvider.GetRequiredService<BotSupervisor>());
            services.AddHostedService<BotRestoreHostedService>();

            services.AddModelSupport();
            services.AddDataSupport();

            services.AddExtensionStore();
            services.AddSingleton<IExtensionLoader, ExtensionAssemblyLoader>();
            // Composed by hand for two reasons. The size ceiling is passed as a value because
            // PlatformOptions lives here in Infrastructure and Application must not reference it. And the
            // bot lookup is a scoped-per-call delegate, because IBotRegistry wraps a DbContext and is
            // scoped while this service is a singleton — injecting it directly would be a captive
            // dependency (and the DI validator rejects it outright).
            services.AddSingleton(serviceProvider =>
            {
                var scopeFactory = serviceProvider.GetRequiredService<IServiceScopeFactory>();

                return new BehaviorExtensionService(
                    serviceProvider.GetRequiredService<IExtensionStore>(),
                    serviceProvider.GetRequiredService<IExtensionLoader>(),
                    serviceProvider.GetRequiredService<IBehaviorCatalog>(),
                    async cancellationToken =>
                    {
                        await using var scope = scopeFactory.CreateAsyncScope();

                        return await scope.ServiceProvider.GetRequiredService<IBotRegistry>().List(cancellationToken);
                    },
                    // Same reason as the listing above: StorageMigrator is scoped because the catalog it writes
                    // wraps a DbContext, and this service is a singleton.
                    async (behaviors, bots, cancellationToken) =>
                    {
                        await using var scope = scopeFactory.CreateAsyncScope();

                        return await scope.ServiceProvider
                            .GetRequiredService<StorageMigrator>()
                            .UpgradeFleet(behaviors, bots, cancellationToken);
                    },
                    serviceProvider.GetRequiredService<IOptions<PlatformOptions>>().Value.MaxExtensionPackageBytes,
                    serviceProvider.GetRequiredService<ILogger<BehaviorExtensionService>>());
            });

            return services;
        }

        /// <summary>
        /// Registers the model subsystem: its options and the credential store.
        /// <para>
        /// The whole section is optional by design. <see cref="ModelOptions"/> has working defaults, no
        /// required fields and no secret, so a host with no <c>Model</c> configuration at all starts
        /// normally and every non-LLM bot works — the provider is contacted lazily at the first request and
        /// never at startup. This is the deliberate opposite of the extension store's fail-fast posture: a
        /// behavior catalog must be complete to route correctly, whereas an absent model degrades exactly
        /// one bot per assignment.
        /// </para>
        /// </summary>
        /// <summary>
        /// Relational storage for behaviors: the engine adapter, the scoped seam, the policy service, and the
        /// footprint sweep.
        /// </summary>
        public IServiceCollection AddDataSupport()
        {
            services.AddOptions<DataOptions>()
                .BindConfiguration(DataOptions.SectionName)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // Handed to Application as a value, for the same reason ModelDefaults is: DataOptions lives here,
            // and Application must not reference Infrastructure.
            services.AddSingleton(serviceProvider =>
            {
                var options = serviceProvider.GetRequiredService<IOptions<DataOptions>>().Value;

                return new DataLimits(
                    options.StatementTimeout,
                    options.MaxRows,
                    options.MaxConnectionsPerBot,
                    options.MaxStoreBytes,
                    options.UpgradeBudget,
                    options.RegistrationTimeout);
            });

            // Singleton: it bounds concurrency ACROSS updates, and every update has its own scope. A scoped
            // counter would count to one and never refuse anything.
            services.AddSingleton<StoreConnectionAllowance>();

            services.AddSingleton<IBotStoreProvider, PostgresBotStoreProvider>();
            services.AddScoped<StorageMigrator>();
            services.AddScoped<BotStoreService>();
            services.AddScoped<StoreReconciliation>();

            // Scoped, and disposed with the update: that disposal is what returns the connection, rolls back
            // an open transaction and resets the connection's role, whatever the update's outcome (FR-029).
            services.AddScoped<DataHealthSignal>();
            services.AddScoped<BotDataService>();
            services.AddScoped<IBotData, BotData>();

            services.AddHostedService<StoreFootprintService>();

            return services;
        }

        public IServiceCollection AddModelSupport()
        {
            services.AddOptions<ModelOptions>()
                .BindConfiguration(ModelOptions.SectionName)
                .ValidateDataAnnotations()
                .ValidateOnStart();
            services.AddSingleton<IValidateOptions<ModelOptions>, ModelOptionsValidator>();

            // Handed to Application as a value: ModelOptions lives here, and Application must not reference
            // Infrastructure — the same reason BehaviorExtensionService takes its size ceiling as a number.
            services.AddSingleton(serviceProvider =>
            {
                var options = serviceProvider.GetRequiredService<IOptions<ModelOptions>>().Value;

                return new ModelDefaults(
                    options.PlatformRequestsPerMinute,
                    options.DefaultRequestsPerMinute,
                    options.DefaultContextCharacterLimit,
                    options.DefaultAnswerCharacterLimit,
                    options.DefaultAttemptTimeout,
                    options.DefaultTotalBudget,
                    options.DefaultMaxRetries);
            });

            services.AddScoped<IModelCredentialStore, ModelCredentialStore>();
            services.AddScoped<ModelCredentialService>();
            services.AddScoped<ModelConfigurationService>();

            services.AddModelHttpClient();
            services.AddSingleton<OpenAIModelProvider>();

            // Selecting the provider by name is what keeps "a second provider is a DI line, not a code
            // change" true: nothing above the port names an implementation, so adding one means adding a
            // case here. The lookup is deferred to first resolve, so an unknown name is reported when a bot
            // actually reaches for a model rather than at startup — the platform must still start with the
            // whole model subsystem misconfigured or absent.
            services.AddSingleton<IModelProvider>(serviceProvider =>
            {
                var provider = serviceProvider.GetRequiredService<IOptions<ModelOptions>>().Value.Provider;

                return provider.Equals("openai", StringComparison.OrdinalIgnoreCase)
                    ? serviceProvider.GetRequiredService<OpenAIModelProvider>()
                    : throw new InvalidOperationException(
                        $"Unknown {ModelOptions.SectionName}:{nameof(ModelOptions.Provider)} \"{provider}\". "
                        + "The only provider this platform ships is \"openai\".");
            });

            // Scoped for the same reason BotHealthTracker is: every update is consumed in its own scope, so
            // one update's verdict cannot leak into another's. It is written by the completion service and
            // read by BotUpdateRouter, which owns every health write.
            services.AddScoped<ModelHealthSignal>();

            // The clock the rolling windows are measured on. Registered rather than taken from
            // TimeProvider.System directly so the window is drivable from a test without sleeping.
            services.TryAddSingleton(TimeProvider.System);
            // Singleton, unlike everything else here: a per-minute window that reset with each update's scope
            // would limit nothing at all.
            services.AddSingleton<ModelRateLimiter>();

            services.AddScoped<ModelUsageService>();
            services.AddHostedService<ModelUsageMaintenanceService>();

            services.AddScoped<ModelCompletionService>();
            // Scoped, so a behavior's seam is bound to the bot whose update is in flight — see IBotContext.
            services.AddScoped<IModelCompletion, BotModelCompletion>();

            return services;
        }

        /// <summary>
        /// The named client the model provider's transport is built on, with the factory's default logging
        /// removed — the third client to get that treatment, and the reason differs slightly from the other
        /// two.
        /// <para>
        /// A Telegram token travels in the request <em>path</em>, so stripping the loggers there is what
        /// makes "tokens are never logged" true at all. A model credential travels in a header, which the
        /// default handlers do not log, so this is the belt to that pair's braces: it makes "no credential
        /// and no message content reaches a log sink" a property of the registration rather than of what
        /// the default handler happens to log in this version of the library.
        /// </para>
        /// </summary>
        public IServiceCollection AddModelHttpClient()
        {
            services.AddHttpClient(nameof(OpenAIModelProvider)).RemoveAllLoggers();

            return services;
        }

        /// <summary>
        /// Registers the two named clients used to reach Telegram, with the factory's default logging
        /// removed.
        /// <para>
        /// This is a confidentiality control, not a noise-reduction one. A bot token is carried in the
        /// request <em>path</em> (<c>api.telegram.org/bot{token}/getMe</c>), and
        /// <see cref="IHttpClientFactory"/>'s default handlers log the full request URI at Information
        /// level — so out of the box every bot's credential is written to the log sink on every call, in
        /// plaintext, for the sink's whole retention period. Stripping those loggers is what makes the
        /// platform's "tokens are never logged" property actually true; the outcomes worth knowing about
        /// are already logged by <see cref="BotSupervisor"/> and <see cref="TelegramBotTokenValidator"/>
        /// without the URI.
        /// </para>
        /// <para>
        /// Three named clients now carry this treatment: these two and the model provider's — see
        /// <see cref="AddModelHttpClient"/>, which explains why the third one's reason is not quite this one.
        /// </para>
        /// </summary>
        public IServiceCollection AddTelegramHttpClients()
        {
            services.AddHttpClient(nameof(BotClientRegistry)).RemoveAllLoggers();
            services.AddHttpClient(nameof(TelegramBotTokenValidator)).RemoveAllLoggers();

            return services;
        }

        /// <summary>
        /// Picks where behavior extensions live: a configured bucket selects durable object storage,
        /// without one they stay in the local plugins directory — which is what keeps local development
        /// and the test suite free of cloud credentials.
        /// <para>
        /// The choice is made when <see cref="IExtensionStore"/> is first resolved, not here, so the S3
        /// client and its credential lookup are never constructed at all on a machine with no bucket
        /// configured.
        /// </para>
        /// </summary>
        public IServiceCollection AddExtensionStore()
        {
            services.AddSingleton<FileSystemExtensionStore>();

            // Region and credentials come from the ambient environment (AWS_REGION plus the task role on
            // ECS), so there is nothing here to keep in sync with the infrastructure.
            services.AddSingleton<IAmazonS3>(_ => new AmazonS3Client());
            services.AddSingleton<S3ExtensionStore>();

            services.AddSingleton<IExtensionStore>(serviceProvider =>
            {
                var options = serviceProvider.GetRequiredService<IOptions<PlatformOptions>>().Value;

                return string.IsNullOrWhiteSpace(options.PluginsBucket)
                    ? serviceProvider.GetRequiredService<FileSystemExtensionStore>()
                    : serviceProvider.GetRequiredService<S3ExtensionStore>();
            });

            return services;
        }

        public IServiceCollection ConfigurePlatformOptions()
        {
            services.AddOptions<PlatformOptions>()
                .BindConfiguration(PlatformOptions.SectionName)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            return services;
        }
    }

    /// <summary>Maps the operator-only admin API.</summary>
    public static WebApplication MapAdminApi(this WebApplication app)
    {
        AdminEndpoints.Map(app);
        return app;
    }

    /// <summary>Maps the per-bot webhook endpoint used outside Development — see <see cref="BotSupervisor"/>.</summary>
    public static WebApplication MapBotWebhook(this WebApplication app)
    {
        app.MapPost("/telegram-bot/webhook/{botId:long}", async (
            long botId,
            Update update,
            HttpRequest request,
            IBotRegistry botRegistry,
            WebhookSecretProvider webhookSecretProvider,
            WebhookBotReceiver receiver,
            CancellationToken cancellationToken) =>
        {
            // Validate the secret first (constant-time) and independently of whether the bot exists, so an
            // unauthenticated caller always sees Unauthorized and cannot enumerate which bot ids are
            // registered (NotFound vs Unauthorized) — the secret is derived from the bot id, not stored.
            var providedSecret = request.Headers["X-Telegram-Bot-Api-Secret-Token"].ToString();
            if (!FixedTimeEquals(providedSecret, webhookSecretProvider.GetSecret(botId)))
            {
                return Results.Unauthorized();
            }

            // A missing or Disabled bot must not process updates — Telegram may still retry a webhook for a
            // bot that was just disabled (its webhook is deleted, but retries are already in flight).
            var registration = await botRegistry.Get(botId, cancellationToken);
            if (registration is null || registration.Status == BotStatus.Disabled)
            {
                return Results.NotFound();
            }

            await receiver.Handle(botId, update, cancellationToken);
            return Results.Ok();
        });

        return app;
    }

    /// <summary>Registers the bot-scope consume filter (see <see cref="BotScopeFilter{T}"/>) on the bus.</summary>
    public static void UseBotScopeFilter(this IConsumePipeConfigurator configurator, IRegistrationContext context) =>
        configurator.UseConsumeFilter(typeof(BotScopeFilter<>), context);

    /// <summary>Constant-time comparison of the webhook secret, mirroring <see cref="AdminApiKeyAuth"/>.</summary>
    private static bool FixedTimeEquals(string provided, string expected)
    {
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);

        return providedBytes.Length == expectedBytes.Length
               && CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }
}