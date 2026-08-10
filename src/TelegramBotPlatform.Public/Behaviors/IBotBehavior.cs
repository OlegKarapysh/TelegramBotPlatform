using TelegramBotPlatform.Public.Data;

namespace TelegramBotPlatform.Public.Behaviors;

/// <summary>
/// The plugin contract for bot behaviors. Built-in behaviors and operator-supplied behavior extensions
/// implement the same interface, so the platform treats them uniformly. A behavior determines what a
/// bot does: the commands and features it exposes to its users.
/// </summary>
public interface IBotBehavior
{
    /// <summary>Stable unique identifier stored on a <c>BotRegistration</c> (e.g. "echo"). Kebab-case.</summary>
    string Key { get; }

    /// <summary>Human-friendly name shown in <c>GET /admin/behaviors</c>.</summary>
    string DisplayName { get; }

    /// <summary>SDK contract version this behavior was built against — see <see cref="BehaviorContractVersion"/>.</summary>
    string ContractVersion { get; }

    /// <summary>
    /// Whether this behavior cannot function without model configuration. Declaring it refuses to register a
    /// bot against this behavior until the bot has a model configured, and refuses to take that
    /// configuration away afterwards.
    /// <para>
    /// A <b>default interface member</b>, and deliberately so: this interface is implemented by every
    /// plugin, so a required member would break every existing build. The default resolves in the host's
    /// assembly — the interface is shared across the plugin load context — so a behavior compiled against an
    /// earlier contract genuinely reports false at runtime with no rebuild.
    /// </para>
    /// </summary>
    bool RequiresModelConfiguration => false;

    /// <summary>
    /// The ordered, versioned scripts that define and evolve this behavior's storage. Empty — the default —
    /// means the behavior has no storage: it is never given a store and never asked for one.
    /// <para>
    /// A <b>default interface member</b>, for the same reason as <see cref="RequiresModelConfiguration"/>:
    /// this interface is implemented by every plugin, so a required member would break every existing build.
    /// The default resolves in the host's assembly, so a behavior compiled against an earlier contract
    /// genuinely reports none at runtime with no rebuild.
    /// </para>
    /// </summary>
    IReadOnlyList<StorageScript> StorageScripts => [];

    /// <summary>
    /// Handle one update for one bot. Should not throw for expected failures; any throw is caught and
    /// contained by the platform but marks the bot's health.
    /// </summary>
    Task HandleUpdate(IBotUpdateContext context, CancellationToken cancellationToken);
}