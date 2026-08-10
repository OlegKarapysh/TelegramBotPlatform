namespace TelegramBotPlatform.Infrastructure.Admin;

/// <summary>Operator-only fleet management API — always off the end-user Telegram surface.</summary>
public static class AdminEndpoints
{
    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/admin").AddEndpointFilter<AdminApiKeyAuth>();

        group.MapPost("/bots", RegisterBot);
        group.MapGet("/bots", ListBots);
        group.MapGet("/bots/{id:long}", GetBot);
        group.MapPost("/bots/{id:long}/disable", DisableBot);
        group.MapPost("/bots/{id:long}/enable", EnableBot);
        group.MapPut("/bots/{id:long}/token", RotateToken);
        group.MapDelete("/bots/{id:long}", RemoveBot);
        group.MapGet("/behaviors", ListBehaviors);

        group.MapGet("/stores", ListStores);
        group.MapDelete("/stores/{botId:long}", DestroyStore);

        group.MapPut("/bots/{id:long}/model", SetBotModel);
        group.MapGet("/bots/{id:long}/model", GetBotModel);
        group.MapDelete("/bots/{id:long}/model", RemoveBotModel);

        group.MapGet("/bots/{id:long}/model/usage", GetBotModelUsage);
        group.MapGet("/model/usage", ListModelUsage);

        group.MapPut("/model/credential", SetPlatformCredential);
        group.MapDelete("/model/credential", RemovePlatformCredential);
        group.MapGet("/model/credential", GetPlatformCredential);
        group.MapPut("/bots/{id:long}/model/credential", SetBotCredential);
        group.MapDelete("/bots/{id:long}/model/credential", RemoveBotCredential);
        group.MapGet("/bots/{id:long}/model/credential", GetBotCredential);

        var uploadSizeLimit = ExtensionUploadSizeLimit.From(
            app.Services.GetRequiredService<IOptions<PlatformOptions>>().Value);

        // The multipart IFormFile parameter auto-attaches anti-forgery metadata, which would require the
        // UseAntiforgery middleware + a token. This is an operator-only, API-key-authenticated machine
        // endpoint (no cookies/browser), so anti-forgery adds nothing — opt out of it.
        group.MapPost("/behaviors", UploadBehaviorExtension).DisableAntiforgery().WithMetadata(uploadSizeLimit);
        group.MapPut("/behaviors/{packageName}", ReplaceBehaviorExtension).DisableAntiforgery().WithMetadata(uploadSizeLimit);
        group.MapDelete("/behaviors/{packageName}", RemoveBehaviorExtension);
    }

    /// <summary>
    /// Raises the transport-level body limit on the two upload endpoints to fit the configured package
    /// ceiling.
    /// <para>
    /// Without this the server's 30 MB default caps the request first, so raising
    /// <see cref="PlatformOptions.MaxExtensionPackageBytes"/> past it would silently not work — the upload
    /// would die on the wire with an opaque 413 before any of this file's friendlier handling ran. The
    /// headroom covers multipart framing (boundaries and part headers), which is counted against the
    /// request body but is not part of the package.
    /// </para>
    /// </summary>
    private sealed record ExtensionUploadSizeLimit(long? MaxRequestBodySize) : IRequestSizeLimitMetadata
    {
        private const long MultipartFramingHeadroom = 1024 * 1024;

        public static ExtensionUploadSizeLimit From(PlatformOptions options) =>
            new(options.MaxExtensionPackageBytes + MultipartFramingHeadroom);
    }

    private static async Task<IResult> RegisterBot(RegisterBotRequest request, BotRegistrationService service, CancellationToken cancellationToken)
    {
        var result = await service.Register(
            request.Label, request.BehaviorKey, request.Token, request.Model?.ToSettings(), cancellationToken);
        return result.IsFailed
            ? MapFailure(result.Errors)
            : Results.Created($"/admin/bots/{result.Value.Id}", ToResponse(result.Value));
    }

    private static async Task<IResult> ListBots(BotRegistrationService service, CancellationToken cancellationToken)
    {
        var bots = await service.List(cancellationToken);
        return Results.Ok(bots.Select(ToResponse));
    }

    private static async Task<IResult> GetBot(long id, BotRegistrationService service, CancellationToken cancellationToken)
    {
        var bot = await service.Get(id, cancellationToken);
        return bot is null ? Results.NotFound() : Results.Ok(ToResponse(bot));
    }

    private static async Task<IResult> DisableBot(long id, BotRegistrationService service, CancellationToken cancellationToken)
    {
        var result = await service.Disable(id, cancellationToken);
        return result.IsFailed ? MapFailure(result.Errors) : Results.Ok();
    }

    private static async Task<IResult> EnableBot(long id, BotRegistrationService service, CancellationToken cancellationToken)
    {
        var result = await service.Enable(id, cancellationToken);
        return result.IsFailed ? MapFailure(result.Errors) : Results.Ok();
    }

    private static async Task<IResult> RotateToken(long id, RotateTokenRequest request, BotRegistrationService service, CancellationToken cancellationToken)
    {
        var result = await service.RotateToken(id, request.Token, cancellationToken);
        return result.IsFailed ? MapFailure(result.Errors) : Results.Ok();
    }

    private static async Task<IResult> RemoveBot(long id, BotRegistrationService service, CancellationToken cancellationToken)
    {
        var result = await service.Remove(id, cancellationToken);
        return result.IsFailed ? MapFailure(result.Errors) : Results.NoContent();
    }

    /// <summary>
    /// Sets or replaces a bot's model configuration. Takes effect on the bot's next request — no restart, no
    /// re-upload — and makes no provider call.
    /// <para>
    /// Only <c>model</c> is required. Every other limit is <c>null</c> for "use the platform default", and
    /// <c>systemPrompt</c> is the exception to that rule: setting it makes it the bot's prompt outright and
    /// the behavior's is discarded in full, while leaving it null hands the prompt back to the behavior.
    /// </para>
    /// </summary>
    private static async Task<IResult> SetBotModel(
        long id,
        SetBotModelRequest request,
        ModelConfigurationService configurations,
        IOptions<ModelOptions> options,
        CancellationToken cancellationToken)
    {
        var result = await configurations.Set(id, request.ToSettings(), cancellationToken);

        return result.IsFailed
            ? MapFailure(result.Errors)
            : Results.Ok(ToResponse(result.Value, options.Value));
    }

    /// <summary>The bot's configuration, with the limits it will actually use already resolved.</summary>
    private static async Task<IResult> GetBotModel(
        long id,
        ModelConfigurationService configurations,
        IOptions<ModelOptions> options,
        CancellationToken cancellationToken)
    {
        var result = await configurations.Get(id, cancellationToken);

        return result.IsFailed
            ? MapFailure(result.Errors)
            : Results.Ok(ToResponse(result.Value, options.Value));
    }

    /// <summary>
    /// Takes the configuration away. Refused with <c>409</c> while the bot's assigned behavior declares it
    /// cannot function without one, carrying the blocking bot id.
    /// </summary>
    private static async Task<IResult> RemoveBotModel(
        long id, ModelConfigurationService configurations, CancellationToken cancellationToken)
    {
        var result = await configurations.Remove(id, cancellationToken);

        return result.IsFailed ? MapFailure(result.Errors) : Results.NoContent();
    }

    /// <summary>
    /// One bot's consumption this month. <c>404</c> when it has none — a bot that has not reached a model
    /// this month has no record, which is different from one that used nothing.
    /// </summary>
    private static async Task<IResult> GetBotModelUsage(
        long id, ModelUsageService usage, CancellationToken cancellationToken)
    {
        var record = await usage.Get(id, cancellationToken);

        return record is null ? Results.NotFound() : Results.Ok(ToResponse(record));
    }

    /// <summary>
    /// Every bot with usage this month, removed bots included, as a list of per-bot records — and
    /// <b>deliberately no total</b>.
    /// <para>
    /// A list of per-bot figures is not an aggregate: every number is still attributable to exactly one bot
    /// and the operator does the summing. But the listing has to exist, because a removed bot's record is
    /// reachable through nothing else — its own bot route is gone — and without it the month would not
    /// reconcile.
    /// </para>
    /// </summary>
    private static async Task<IResult> ListModelUsage(ModelUsageService usage, CancellationToken cancellationToken) =>
        Results.Ok((await usage.List(cancellationToken)).Select(ToResponse));

    // Model credentials. Six routes, and one property runs through all of them: NONE of them calls the
    // model provider, on the way in or on the way out.
    //
    // That is a decision, not an omission. Verifying a key at the write would mean an operator could not
    // configure the platform while the provider was down or unreachable from this network — so a key is
    // accepted on its shape alone and proved only when a bot first uses it. What that costs is real: a
    // mistyped key looks accepted until a user hits it. What pays for it is InvalidCredentialError carrying
    // the SCOPE that was used, so the failure names which of the two credentials to correct.
    //
    // And no route returns a credential. There is no shape here that could: a read answers
    // { configured, scope, updatedAt } and nothing else, which is the whole of what an operator can learn.

    /// <summary>
    /// Sets or replaces the platform-default credential. Idempotent, takes effect on the next request with
    /// no restart, and makes no provider call.
    /// </summary>
    private static async Task<IResult> SetPlatformCredential(
        SetCredentialRequest request, ModelCredentialService credentials, CancellationToken cancellationToken)
    {
        var result = await credentials.SetPlatform(request.ApiKey, cancellationToken);

        return result.IsFailed ? MapFailure(result.Errors) : Results.NoContent();
    }

    /// <summary>
    /// Removes the platform default. Bots with their own credential keep working; bots relying on the
    /// default begin reporting <em>not configured</em>. Makes no provider call.
    /// </summary>
    private static async Task<IResult> RemovePlatformCredential(
        ModelCredentialService credentials, CancellationToken cancellationToken)
    {
        await credentials.RemovePlatform(cancellationToken);

        return Results.NoContent();
    }

    /// <summary>Whether a platform default is configured and when it last changed — never its value.</summary>
    private static async Task<IResult> GetPlatformCredential(
        ModelCredentialService credentials, CancellationToken cancellationToken) =>
        Results.Ok(ToResponse(await credentials.PlatformStatus(cancellationToken)));

    /// <summary>
    /// Sets or replaces one bot's own credential, which takes precedence over the platform default for that
    /// bot's requests only. <c>404</c> if the bot does not exist. Makes no provider call.
    /// </summary>
    private static async Task<IResult> SetBotCredential(
        long id,
        SetCredentialRequest request,
        ModelCredentialService credentials,
        CancellationToken cancellationToken)
    {
        var result = await credentials.SetForBot(id, request.ApiKey, cancellationToken);

        return result.IsFailed ? MapFailure(result.Errors) : Results.NoContent();
    }

    /// <summary>
    /// Removes one bot's own credential; it falls back to the platform default, or reports <em>not
    /// configured</em> when there is none. Makes no provider call.
    /// </summary>
    private static async Task<IResult> RemoveBotCredential(
        long id, ModelCredentialService credentials, CancellationToken cancellationToken)
    {
        await credentials.RemoveForBot(id, cancellationToken);

        return Results.NoContent();
    }

    /// <summary>
    /// Whether this bot would find a credential, and <b>which rung would answer</b> — its own or the
    /// platform default. That makes the resolution order legible from one call instead of leaving an
    /// operator to cross-reference two. Never returns the value.
    /// </summary>
    private static async Task<IResult> GetBotCredential(
        long id,
        ModelCredentialService credentials,
        BotRegistrationService bots,
        CancellationToken cancellationToken)
    {
        // Checked so a bot that does not exist is reported as missing rather than as "no credential
        // configured", which would read as a thing an operator could fix by setting one.
        if (await bots.Get(id, cancellationToken) is null)
        {
            return Results.NotFound();
        }

        return Results.Ok(ToResponse(await credentials.BotStatus(id, cancellationToken)));
    }

    /// <summary>
    /// The assignable behaviors, plus every package held in the extension store — including any that
    /// failed to load, so an operator can see why a behavior is missing and repair it by name.
    /// </summary>
    private static IResult ListBehaviors(IBehaviorCatalog catalog, BehaviorExtensionService extensions) =>
        Results.Ok(new { behaviors = catalog.List(), packages = extensions.Packages });

    /// <summary>
    /// Lists every bot store: which bot owns it, what storage version it is on, and how big it was at the last
    /// sweep (FR-031).
    /// <para>
    /// <c>bytes</c> and <c>measuredAt</c> are null until the first sweep, and are the figure the footprint
    /// limit is compared against rather than a live measurement — so what refuses a write and what an operator
    /// reads here are the same number by construction. <c>orphaned</c> means the bot was removed and its data
    /// deliberately outlived the registration.
    /// </para>
    /// <para>
    /// There is no field here that could carry a credential, a connection string or a stored value, and that
    /// is deliberate: the response is built from the catalog alone, which never sees inside a store.
    /// </para>
    /// </summary>
    private static async Task<IResult> ListStores(BotStoreService stores, CancellationToken cancellationToken)
    {
        var result = await stores.List(cancellationToken);

        return result.IsFailed
            ? MapFailure(result.Errors)
            : Results.Ok(new
            {
                stores = result.Value.Select(store => new
                {
                    botId = store.BotId,
                    telegramBotId = store.TelegramBotId,
                    behaviorKey = store.BehaviorKey,
                    version = store.Version,
                    bytes = store.Bytes,
                    measuredAt = store.MeasuredAt,
                    orphaned = store.Orphaned
                })
            });
    }

    /// <summary>
    /// Destroys a bot's store — explicit, irreversible, and confirmed in the response (FR-031).
    /// <para>
    /// Refused with 409 while the bot is enabled: disable it first. Re-enabling afterwards gives the bot a
    /// fresh, empty store at the behavior's current version through the same create-or-reattach path
    /// registration uses, so there is no separate recreate mechanism to get wrong.
    /// </para>
    /// <para>
    /// An orphaned store — one whose bot was removed — is addressed by that bot's Telegram id, because
    /// removing the bot took its registry id with it. A live registration always resolves first.
    /// </para>
    /// </summary>
    private static async Task<IResult> DestroyStore(
        long botId, BotStoreService stores, CancellationToken cancellationToken)
    {
        var result = await stores.Destroy(botId, cancellationToken);

        return result.IsFailed
            ? MapFailure(result.Errors)
            : Results.Ok(new
            {
                destroyed = true,
                botId = result.Value.BotId,
                telegramBotId = result.Value.TelegramBotId,
                behaviorKey = result.Value.BehaviorKey,
                bytes = result.Value.Bytes
            });
    }

    /// <summary>
    /// Uploads a compiled behavior-extension assembly, loads it, and registers every <see cref="IBotBehavior"/>
    /// it contains. Create-only: a name already in the store is a conflict, so an accidental re-upload can
    /// never silently supersede a working extension — use <c>PUT</c> for that. A bad extension is rejected
    /// without affecting the running platform or any bot.
    /// </summary>
    private static async Task<IResult> UploadBehaviorExtension(
        IFormFile package,
        BehaviorExtensionService behaviorExtensionService,
        IOptions<PlatformOptions> platformOptions,
        CancellationToken cancellationToken)
    {
        if (RejectIfTooLarge(package, platformOptions.Value) is { } tooLarge)
        {
            return tooLarge;
        }

        await using var stream = package.OpenReadStream();
        var result = await behaviorExtensionService.Upload(package.FileName, stream, cancellationToken);

        // Echo the name the service actually stored under, not a re-derivation of the client's — the two
        // differ whenever the supplied name carried a path or padding.
        return result.IsFailed
            ? MapFailure(result.Errors)
            : Results.Created(
                $"/admin/behaviors/{result.Value.PackageName}",
                new { loaded = result.Value.BehaviorKeys, assembly = result.Value.PackageName });
    }

    /// <summary>
    /// Replaces a stored extension with a new build, hot-swapping its behaviors for bots already running.
    /// A replacement that fails to load, collides, or would take away a behavior a bot is still assigned to
    /// changes nothing at all.
    /// </summary>
    private static async Task<IResult> ReplaceBehaviorExtension(
        string packageName,
        IFormFile package,
        BehaviorExtensionService extensions,
        IOptions<PlatformOptions> platformOptions,
        CancellationToken cancellationToken)
    {
        if (RejectIfTooLarge(package, platformOptions.Value) is { } tooLarge)
        {
            return tooLarge;
        }

        await using var stream = package.OpenReadStream();
        var result = await extensions.Replace(packageName, stream, cancellationToken);

        // The three storage fields are added rather than replacing anything: the replacement carries the
        // fleet's stores with it and the call does not return until that has ended either way, so the response
        // has to say which outcome occurred (FR-019). storesCreated is separate from storesUpgraded on
        // purpose — a behavior whose earlier version shipped no scripts has assigned bots with no store, and
        // the upgrade builds those from version 1.
        return result.IsFailed
            ? MapFailure(result.Errors)
            : Results.Ok(new
            {
                loaded = result.Value.BehaviorKeys,
                assembly = result.Value.PackageName,
                storesUpgraded = result.Value.StoresUpgraded,
                storesCreated = result.Value.StoresCreated,
                version = result.Value.Version
            });
    }

    /// <summary>Removes a stored extension. Refused while a registered bot is still assigned to one of its behaviors.</summary>
    private static async Task<IResult> RemoveBehaviorExtension(
        string packageName, BehaviorExtensionService extensions, CancellationToken cancellationToken)
    {
        var result = await extensions.Remove(packageName, cancellationToken);

        return result.IsFailed ? MapFailure(result.Errors) : Results.NoContent();
    }

    /// <summary>
    /// Rejects an oversized package with a message naming the limit, rather than letting it die on the wire.
    /// <para>
    /// This is the friendly half of the ceiling, not the enforcing one: form binding has already buffered
    /// the part (in memory to 64 KB, then to a temp file) by the time this runs, so it bounds what the
    /// platform loads into <em>managed memory</em>, not what it accepts off the socket. The transport bound
    /// is <see cref="ExtensionUploadSizeLimit"/>, which the server applies before reading the body at all.
    /// </para>
    /// </summary>
    private static IResult? RejectIfTooLarge(IFormFile package, PlatformOptions options)
    {
        if (package.Length <= options.MaxExtensionPackageBytes)
        {
            return null;
        }

        var limitInMegabytes = options.MaxExtensionPackageBytes / (1024d * 1024d);

        return Results.Json(
            new { error = $"Package exceeds the {limitInMegabytes.ToString("0.#", CultureInfo.InvariantCulture)} MB limit." },
            statusCode: StatusCodes.Status413PayloadTooLarge);
    }

    /// <summary>
    /// Maps a domain failure to the closest HTTP status; never echoes back a token.
    /// <para>
    /// The extension lifecycle reports failures as <see cref="ExtensionError"/> subtypes, so its mapping is
    /// by type and survives any rewording. The bot endpoints still return plain errors, which the message
    /// checks below cover — those are the fallback, not the primary mechanism.
    /// </para>
    /// </summary>
    private static IResult MapFailure(IReadOnlyList<IError> errors)
    {
        var error = errors.Count > 0 ? errors[0] : null;
        var message = error?.Message ?? "The request could not be completed.";

        switch (error)
        {
            // A store that cannot be reached is neither the caller's fault nor a missing resource — it is
            // the platform being temporarily unable to serve, so it must not be reported as a 400.
            case StoreUnavailableError:
                return Results.Json(new { error = message }, statusCode: StatusCodes.Status503ServiceUnavailable);

            case PackageNotFoundError:
                return Results.NotFound(new { error = message });

            case ExtensionConflictError:
                return Results.Conflict(new { error = message });

            // An in-use refusal carries the blocking bot ids so tooling need not parse the message.
            case BehaviorInUseError inUse:
                return Results.Conflict(new { error = message, bots = inUse.BotIds });

            case ModelConfigurationNotFoundError:
                return Results.NotFound(new { error = message });

            case ModelConfigurationInUseError inUse:
                return Results.Conflict(new { error = message, bots = inUse.BotIds });

            // The storage families, mapped by type for the reason ExtensionErrors are: the status an operator's
            // tooling branches on must not depend on how a message happens to be worded.

            // A sequence a package cannot be made available with — the operator's own input, so a 400.
            case InvalidScriptSequenceError:
                return Results.BadRequest(new { error = message });

            // Both are refusals about the state the stores are already in, not about the request's shape: the
            // package rewrote a script a store ran, or is behind one. The script and versions travel as fields
            // so tooling need not parse the message for them.
            case ScriptHistoryRewrittenError rewritten:
                return Results.Conflict(new { error = message, script = rewritten.Script, version = rewritten.Version });

            case ScriptDowngradeError downgrade:
                return Results.Conflict(
                    new { error = message, packageVersion = downgrade.PackageVersion, storeVersion = downgrade.StoreVersion });

            case UpgradeBudgetExceededError budget:
                return Results.Conflict(new { error = message, budget = budget.Budget });

            case StoreUpgradeFailedError failed:
                return Results.Conflict(new { error = message, bot = failed.BotId, version = failed.Version });

            case StoreInUseError storeInUse:
                return Results.Conflict(new { error = message, bot = storeInUse.BotId });

            case StoreNotFoundError:
                return Results.NotFound(new { error = message });

            // The database being unreachable is the platform temporarily unable to serve, exactly as an
            // unreachable extension store is — never the caller's fault, so never a 400.
            case DataStoreUnavailableError:
                return Results.Json(new { error = message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (message.Contains("already registered", StringComparison.OrdinalIgnoreCase)
            || message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Conflict(new { error = message });
        }

        if (message.Contains("was not found", StringComparison.OrdinalIgnoreCase))
        {
            return Results.NotFound(new { error = message });
        }

        return Results.BadRequest(new { error = message });
    }

    private static object ToResponse(BotRegistration bot) => new
    {
        botId = bot.Id,
        telegramBotId = bot.TelegramBotId,
        username = bot.Username,
        label = bot.Label,
        behaviorKey = bot.BehaviorKey,
        status = bot.Status.ToString(),
        createdAt = bot.CreatedAt,
        updatedAt = bot.UpdatedAt
    };

    /// <summary>
    /// A credential read-back. Three fields, and deliberately no fourth: there is no representation here in
    /// which a key could travel, so no future edit can leak one by widening a shape.
    /// </summary>
    private static object ToResponse(CredentialStatus status) => new
    {
        configured = status.Configured,
        scope = status.Scope?.ToString(),
        updatedAt = status.UpdatedAt
    };

    /// <summary>
    /// A bot's model configuration as an operator reads it back: what they set, plus an <c>effective</c>
    /// block of the limits the platform will actually use — their overrides resolved over the platform
    /// defaults. Debugging a limit against a set of nulls means reconciling two sources by hand, which is
    /// exactly the moment an operator is most likely to get it wrong.
    /// </summary>
    private static object ToResponse(BotModelConfiguration configuration, ModelOptions defaults)
    {
        var settings = configuration.Settings;
        var fromOperator = settings.SystemPrompt is not null;

        return new
        {
            botId = configuration.BotId,
            model = settings.Model,
            systemPrompt = settings.SystemPrompt,
            promptSource = (fromOperator ? PromptSource.Operator : PromptSource.Behavior).ToString(),
            // The note is not decoration. When the behavior owns the prompt there is no text to show — it is
            // composed while an update is being handled, so nothing exists to display in advance — and an
            // operator seeing a bare null would reasonably conclude their bot has no instructions at all.
            promptSourceNote = fromOperator
                ? "This bot's prompt is yours; the behavior's is discarded. Clear systemPrompt to hand it back."
                : "This bot's behavior supplies its own prompt per request; it cannot be shown here. "
                  + "Set systemPrompt to take it over.",
            temperature = settings.Temperature,
            topP = settings.TopP,
            effective = new
            {
                requestsPerMinute = settings.RequestsPerMinute ?? defaults.DefaultRequestsPerMinute,
                contextCharacterLimit = settings.ContextCharacterLimit ?? defaults.DefaultContextCharacterLimit,
                answerCharacterLimit = settings.AnswerCharacterLimit ?? defaults.DefaultAnswerCharacterLimit,
                attemptTimeout = settings.AttemptTimeout ?? defaults.DefaultAttemptTimeout,
                totalBudget = settings.TotalBudget ?? defaults.DefaultTotalBudget,
                maxRetries = settings.MaxRetries ?? defaults.DefaultMaxRetries
            },
            updatedAt = configuration.UpdatedAt
        };
    }

    /// <summary>
    /// One bot's usage record. The <c>note</c> is required rather than decorative: the two figures measure
    /// different things — attempts against tokens billed — and an operator reconciling an invoice who reads
    /// them as one number would draw exactly the wrong conclusion from a bot that has been failing all month.
    /// </summary>
    private static object ToResponse(BotModelUsage usage) => new
    {
        botId = usage.BotId,
        label = usage.BotLabel,
        periodStart = usage.PeriodStart,
        requestCount = usage.RequestCount,
        inputTokens = usage.InputTokens,
        outputTokens = usage.OutputTokens,
        removed = usage.BotRemoved,
        note = "requestCount includes retried and failed provider attempts; token figures are exactly what "
               + "the provider reported."
    };

    private sealed record RegisterBotRequest(
        string Label, string BehaviorKey, string Token, SetBotModelRequest? Model = null);

    private sealed record RotateTokenRequest(string Token);

    private sealed record SetCredentialRequest(string ApiKey);

    /// <summary>
    /// The configuration an operator submits. Every field but <c>Model</c> is optional and <c>null</c> means
    /// "use the platform default" — so this deliberately mirrors <see cref="BotModelSettings"/> rather than
    /// flattening the defaults in, which would freeze them into the row.
    /// </summary>
    private sealed record SetBotModelRequest(
        string Model,
        string? SystemPrompt = null,
        float? Temperature = null,
        float? TopP = null,
        int? RequestsPerMinute = null,
        int? ContextCharacterLimit = null,
        int? AnswerCharacterLimit = null,
        TimeSpan? AttemptTimeout = null,
        TimeSpan? TotalBudget = null,
        int? MaxRetries = null)
    {
        public BotModelSettings ToSettings() => new(
            Model,
            SystemPrompt,
            Temperature,
            TopP,
            RequestsPerMinute,
            ContextCharacterLimit,
            AnswerCharacterLimit,
            AttemptTimeout,
            TotalBudget,
            MaxRetries);
    }
}