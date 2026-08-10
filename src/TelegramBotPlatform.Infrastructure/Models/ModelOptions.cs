namespace TelegramBotPlatform.Infrastructure.Models;

/// <summary>
/// The <c>Model</c> configuration section: which provider, where it lives, and the platform-wide defaults
/// every bot falls back to.
/// <para>
/// <b>It holds no secret.</b> There is deliberately no <c>Model:ApiKey</c> — credentials are set through the
/// admin API and stored encrypted, so nothing here needs a secret store, and the whole section can be
/// absent without the host failing to start.
/// </para>
/// <para>
/// Every <c>Default*</c> value is a <b>fallback, not a cap</b>: a bot's own row overrides it, and moving one
/// here moves every bot that never overrode it.
/// </para>
/// </summary>
public sealed record ModelOptions
{
    public const string SectionName = "Model";

    /// <summary>Selects the registered provider implementation. Only <c>openai</c> ships today.</summary>
    public string Provider { get; init; } = "openai";

    /// <summary>
    /// An OpenAI-compatible endpoint for a proxy or gateway; unset means the provider's own. Validated as an
    /// absolute URI when set.
    /// </summary>
    public string? BaseAddress { get; init; }

    /// <summary>
    /// The platform-wide ceiling, checked before any bot's own limit so a saturated platform is never
    /// misattributed to whichever bot happened to ask.
    /// <para>
    /// <b>This counter is per process.</b> Correct while the service runs as a single task, and wrong the
    /// moment a second one does — two tasks would allow twice this number between them, with neither aware
    /// of the other. The note lives here, next to the setting it invalidates, rather than only in a spec:
    /// scaling out needs a shared counter first, and cross-instance coordination is out of scope.
    /// </para>
    /// </summary>
    [Range(1, int.MaxValue)]
    public int PlatformRequestsPerMinute { get; init; } = 600;

    /// <summary>Per-bot rolling-minute limit for a bot that sets none. Isolated per bot, unlike the ceiling above.</summary>
    [Range(1, int.MaxValue)]
    public int DefaultRequestsPerMinute { get; init; } = 20;

    /// <summary>Characters across the effective system prompt plus every submitted turn.</summary>
    [Range(1, int.MaxValue)]
    public int DefaultContextCharacterLimit { get; init; } = 8000;

    /// <summary>Characters of returned answer text.</summary>
    [Range(1, int.MaxValue)]
    public int DefaultAnswerCharacterLimit { get; init; } = 2000;

    /// <summary>One provider attempt.</summary>
    public TimeSpan DefaultAttemptTimeout { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>The whole operation, retries and backoff included — so it must be at least one attempt long.</summary>
    public TimeSpan DefaultTotalBudget { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Retries <em>after</em> the first attempt. Zero is a legitimate setting: it disables retry.</summary>
    [Range(0, 10)]
    public int DefaultMaxRetries { get; init; } = 3;

    /// <summary>How often the completed-month usage sweep runs, on top of the one at startup.</summary>
    public TimeSpan UsagePurgeInterval { get; init; } = TimeSpan.FromDays(1);
}

/// <summary>
/// The rules data annotations cannot express: positive intervals, and the two-field relationship that makes
/// the retry budget coherent. Runs under <c>ValidateOnStart</c>, so a misconfiguration fails the host rather
/// than the first user message.
/// </summary>
public sealed class ModelOptionsValidator : IValidateOptions<ModelOptions>
{
    public ValidateOptionsResult Validate(string? name, ModelOptions options)
    {
        var failures = new List<string>();

        if (options.DefaultAttemptTimeout <= TimeSpan.Zero)
        {
            failures.Add($"{ModelOptions.SectionName}:DefaultAttemptTimeout must be greater than zero.");
        }

        if (options.DefaultTotalBudget <= TimeSpan.Zero)
        {
            failures.Add($"{ModelOptions.SectionName}:DefaultTotalBudget must be greater than zero.");
        }

        if (options.UsagePurgeInterval <= TimeSpan.Zero)
        {
            failures.Add($"{ModelOptions.SectionName}:UsagePurgeInterval must be greater than zero.");
        }

        // A budget shorter than a single attempt makes the retry count unreachable — the request would be
        // abandoned before the first attempt could even finish.
        if (options.DefaultTotalBudget < options.DefaultAttemptTimeout)
        {
            failures.Add(
                $"{ModelOptions.SectionName}:DefaultTotalBudget ({options.DefaultTotalBudget}) must be at least "
                + $"{ModelOptions.SectionName}:DefaultAttemptTimeout ({options.DefaultAttemptTimeout}).");
        }

        if (!string.IsNullOrWhiteSpace(options.BaseAddress)
            && !Uri.TryCreate(options.BaseAddress, UriKind.Absolute, out _))
        {
            failures.Add(
                $"{ModelOptions.SectionName}:BaseAddress must be an absolute URI when set (e.g. https://api.openai.com/v1).");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}