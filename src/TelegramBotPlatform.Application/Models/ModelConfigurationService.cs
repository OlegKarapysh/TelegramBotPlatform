namespace TelegramBotPlatform.Application.Models;

/// <summary>
/// A bot's model configuration: what an operator sets, reads back and takes away.
/// <para>
/// <b>Validation here is structural and nothing else.</b> Whether a model name exists, and whether this
/// account can reach it, are provider facts — checking them would make configuring the platform depend on
/// the provider being up, which is exactly what an operator cannot afford during an outage. Those surface
/// at the first request as <see cref="UnknownModelError"/> naming the model.
/// </para>
/// </summary>
public sealed class ModelConfigurationService(
    IModelConfigurationStore store, IBotRegistry botRegistry, IBehaviorCatalog behaviorCatalog)
{
    public async Task<Result<BotModelConfiguration>> Set(
        long botId, BotModelSettings settings, CancellationToken cancellationToken = default)
    {
        if (await botRegistry.Get(botId, cancellationToken) is null)
        {
            return new Error($"Bot {botId} was not found.");
        }

        if (Validate(settings) is { } invalid)
        {
            return invalid;
        }

        return await store.Set(botId, Normalise(settings), cancellationToken);
    }

    public async Task<Result<BotModelConfiguration>> Get(long botId, CancellationToken cancellationToken = default)
    {
        var configuration = await store.Get(botId, cancellationToken);

        return configuration is null
            ? new ModelConfigurationNotFoundError($"Bot {botId} has no model configuration.")
            : configuration;
    }

    /// <summary>
    /// Removes the configuration, unless the bot's assigned behavior cannot work without one.
    /// <para>
    /// The refusal exists because the alternative is worse than an error: the bot would keep running,
    /// keep receiving updates, and answer every one of them with <em>not configured</em> — working from
    /// the operator's point of view right up until a user complains.
    /// </para>
    /// </summary>
    public async Task<Result> Remove(long botId, CancellationToken cancellationToken = default)
    {
        var registration = await botRegistry.Get(botId, cancellationToken);
        if (registration is null)
        {
            return new Error($"Bot {botId} was not found.");
        }

        if (behaviorCatalog.TryGet(registration.BehaviorKey, out var behavior)
            && behavior is { RequiresModelConfiguration: true })
        {
            return new ModelConfigurationInUseError(
                $"Bot {botId} is assigned behavior \"{registration.BehaviorKey}\", which requires model configuration.",
                [botId]);
        }

        if (!await store.Remove(botId, cancellationToken))
        {
            return new ModelConfigurationNotFoundError($"Bot {botId} has no model configuration.");
        }

        return Result.Ok();
    }

    /// <summary>
    /// Whether this bot's behavior declares that it cannot function without model configuration — the
    /// question both registration and removal turn on.
    /// </summary>
    public bool RequiresConfiguration(string behaviorKey) =>
        behaviorCatalog.TryGet(behaviorKey, out var behavior) && behavior is { RequiresModelConfiguration: true };

    /// <summary>
    /// Every structural rule, in one place, each failing with a message naming the field. None of them needs
    /// the provider.
    /// </summary>
    public static Error? Validate(BotModelSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.Model))
        {
            return new Error("model must not be blank.");
        }

        if (settings.Model.Length > 128)
        {
            return new Error("model must be 128 characters or fewer.");
        }

        if (settings.Temperature is { } temperature and (< 0f or > 2f))
        {
            return new Error("temperature must be between 0 and 2.");
        }

        if (settings.TopP is { } topP and (<= 0f or > 1f))
        {
            return new Error("topP must be greater than 0 and at most 1.");
        }

        if (settings.RequestsPerMinute is < 1)
        {
            return new Error("requestsPerMinute must be at least 1.");
        }

        if (settings.ContextCharacterLimit is < 1)
        {
            return new Error("contextCharacterLimit must be at least 1.");
        }

        if (settings.AnswerCharacterLimit is < 1)
        {
            return new Error("answerCharacterLimit must be at least 1.");
        }

        if (settings.AttemptTimeout is { } attemptTimeout && attemptTimeout <= TimeSpan.Zero)
        {
            return new Error("attemptTimeout must be greater than zero.");
        }

        if (settings.TotalBudget is { } totalBudget && totalBudget <= TimeSpan.Zero)
        {
            return new Error("totalBudget must be greater than zero.");
        }

        if (settings.MaxRetries is < 0 or > 10)
        {
            return new Error("maxRetries must be between 0 and 10.");
        }

        // A budget shorter than a single attempt makes the retry count unreachable: the operation would be
        // abandoned before one attempt could finish, so "retried up to N times" would never happen.
        if (settings.TotalBudget is { } budget && settings.AttemptTimeout is { } attempt && budget < attempt)
        {
            return new Error("totalBudget must be at least attemptTimeout.");
        }

        return null;
    }

    /// <summary>
    /// A whitespace-only prompt becomes null on the way in, so <em>cleared</em> and <em>never set</em> are
    /// one state rather than two.
    /// <para>
    /// This is what keeps prompt resolution the single <c>??</c> it is meant to be. Without it, an operator
    /// clearing a prompt by submitting <c>" "</c> would leave a prompt that is technically set — the
    /// behavior's would stay discarded, and the bot would be instructed with a space.
    /// </para>
    /// </summary>
    private static BotModelSettings Normalise(BotModelSettings settings) =>
        settings with
        {
            Model = settings.Model.Trim(),
            SystemPrompt = string.IsNullOrWhiteSpace(settings.SystemPrompt) ? null : settings.SystemPrompt
        };
}