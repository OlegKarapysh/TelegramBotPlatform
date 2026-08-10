using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace TelegramBotPlatform.IntegrationTests.Infrastructure;

/// <summary>
/// The store the platform's tables live in for one test. Held as an object rather than a name so two
/// <see cref="PlatformTestHost"/>s can deliberately share one — which is how a restart is simulated:
/// the second host starts against the first host's data, exactly as a redeployed container does.
/// </summary>
public sealed class PlatformDatabase
{
    public string Name { get; } = $"platform-{Guid.NewGuid():N}";

    /// <summary>
    /// Passed explicitly so sharing is a property of this object rather than of EF's process-wide
    /// provider cache — two hosts share data when, and only when, they share a <see cref="PlatformDatabase"/>.
    /// </summary>
    public InMemoryDatabaseRoot Root { get; } = new();
}

/// <summary>What a test may vary about the platform it boots. Every default is the ordinary case.</summary>
public sealed record PlatformTestSettings
{
    public string AdminApiKey { get; init; } = "integration-tests-admin-key";

    /// <summary>
    /// Deliberately shares its path with the webhook route this host maps, so the URL the supervisor
    /// registers with Telegram can be posted straight back to this app — see
    /// <see cref="PlatformTestHost.RegisteredWebhookPath"/>.
    /// </summary>
    public string WebhookBaseUrl { get; init; } = "https://platform.test/telegram-bot/webhook";

    public long MaxExtensionPackageBytes { get; init; } = 25L * 1024 * 1024;

    /// <summary>Short so a test that deliberately breaks the store fails fast instead of retrying for 30s.</summary>
    public TimeSpan ExtensionStoreStartupTimeout { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Where extension packages are stored. A fresh temp directory, owned and deleted by the host, when null.</summary>
    public string? PluginsDirectory { get; init; }

    /// <summary>A fresh, empty database when null.</summary>
    public PlatformDatabase? Database { get; init; }

    /// <summary>
    /// The bot store engine. Supplied — alongside a shared <see cref="Database"/> — when a test needs the
    /// stores to outlive the host, which is what a redeploy is: the process is replaced, the database it was
    /// talking to is not. A test that passes one owns it and disposes it; a host that makes its own disposes
    /// that.
    /// </summary>
    public SqliteBotStoreProvider? Stores { get; init; }

    /// <summary>
    /// Replaces the real extension store. Only for the failures a healthy local directory cannot produce —
    /// an unreachable store — which the platform is required to treat very differently from an empty one.
    /// </summary>
    public IExtensionStore? ExtensionStore { get; init; }

    // The Model:* knobs. Each has a default generous enough that a test which does not care about limits or
    // deadlines is unaffected by them; a test that IS about one tightens exactly that one.

    /// <summary>
    /// Whether to write a <c>Model</c> section at all. False starts the host exactly as a deployment with no
    /// model configuration does — which must be an ordinary start, since every value has a working default
    /// and the section holds no secret.
    /// </summary>
    public bool ConfigureModelSection { get; init; } = true;

    /// <summary>
    /// An OpenAI-compatible endpoint to point the provider at. Set only by the test that proves startup does
    /// not depend on it being reachable; unset everywhere else, where the provider is substituted anyway.
    /// </summary>
    public string? ModelBaseAddress { get; init; }

    /// <summary>The platform-wide ceiling. High by default, so only a test about saturation ever meets it.</summary>
    public int PlatformRequestsPerMinute { get; init; } = 1000;

    /// <summary>The per-bot default limit. Likewise high, so an ordinary exchange never trips it.</summary>
    public int DefaultRequestsPerMinute { get; init; } = 100;

    /// <summary>
    /// One provider attempt. Short, because the two deadlines are the one thing an injected clock cannot
    /// stand in for — they are real timers, so a test about them waits on a real (small) duration.
    /// </summary>
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The whole operation, retries and backoff included. Must stay at or above <see cref="AttemptTimeout"/>.</summary>
    public TimeSpan TotalBudget { get; init; } = TimeSpan.FromSeconds(5);

    // The Data:* knobs, on the same principle as the model ones above: every default is generous enough that
    // a test which is not about a limit never meets it, and a test that IS about one tightens exactly that one.

    /// <summary>One statement's deadline. Short, because a hang test waits on a real timer.</summary>
    public TimeSpan StatementTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The row ceiling for one query. High enough that only a test about it produces that many.</summary>
    public int MaxRows { get; init; } = 1000;

    public int MaxConnectionsPerBot { get; init; } = 4;

    /// <summary>
    /// The footprint ceiling. <c>DataOptions</c> validates a 1 MiB floor, so a test about the limit has to
    /// write past a real megabyte rather than pick a small number.
    /// </summary>
    public long MaxStoreBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>
    /// How often footprints are re-measured. Long by default so no sweep lands in the middle of an unrelated
    /// test; the one test about SC-013's "within one interval" shortens it.
    /// </summary>
    public TimeSpan FootprintInterval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>The whole-fleet upgrade budget. A test about FR-034 shortens it to something it can exhaust.</summary>
    public TimeSpan UpgradeBudget { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan RegistrationTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// An extra logging provider to attach to the host, for a test that has to read what the platform
    /// wrote. Only the secret sweep needs this; every other test leaves logs alone.
    /// </summary>
    public ILoggerProvider? LoggerProvider { get; init; }

    /// <summary>
    /// The host's minimum log level. Left at <c>Warning</c> so ordinary runs stay quiet; a test scanning for
    /// a leak sets <c>Trace</c>, because "at any level" is the claim being checked and a quiet host would
    /// make the scan pass by having nothing to find.
    /// </summary>
    public string MinimumLogLevel { get; init; } = "Warning";
}