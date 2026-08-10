namespace TelegramBotPlatform.Application.Data;

/// <summary>
/// The kinds of failure the <em>store lifecycle</em> distinguishes — upload validation, upgrade, and the
/// operator's destroy — as types rather than message text, so <c>AdminEndpoints.MapFailure</c> picks a status
/// code from the type in the way <c>ExtensionErrors</c> established.
/// <para>
/// Separate from <see cref="DataError"/> on purpose: these are answered to an <em>operator</em> by the admin
/// API and never reach a behavior, exactly as the two configuration errors at the foot of
/// <c>ModelErrors</c> are.
/// </para>
/// </summary>
public abstract class StoreError(string message) : Error(message);

/// <summary>
/// The behavior's script sequence is not a sequence: a gap, a duplicate version, one that does not start at
/// 1, or a script with no name or no statements. Refused before anything is stored.
/// </summary>
public sealed class InvalidScriptSequenceError(string message) : StoreError(message);

/// <summary>
/// The package changes the content of a script some store has already run. Refused, naming the script:
/// history is not rewritten under stores that already applied it, because the recorded version would stop
/// describing what the store actually contains.
/// </summary>
public sealed class ScriptHistoryRewrittenError(string message, int version, string script) : StoreError(message)
{
    public int Version { get; } = version;

    public string Script { get; } = script;
}

/// <summary>The package's highest version is below what an existing store has already applied. There are no down-migrations.</summary>
public sealed class ScriptDowngradeError(string message, int packageVersion, int storeVersion) : StoreError(message)
{
    public int PackageVersion { get; } = packageVersion;

    public int StoreVersion { get; } = storeVersion;
}

/// <summary>
/// A script failed against one store during an upgrade. Carries the bot so an operator knows which one to
/// look at; every store is left on the previous version.
/// </summary>
public sealed class StoreUpgradeFailedError(string message, long? botId, int version) : StoreError(message)
{
    public long? BotId { get; } = botId;

    public int Version { get; } = version;
}

/// <summary>The whole-fleet upgrade budget elapsed. Everything rolled back; the previous package keeps serving.</summary>
public sealed class UpgradeBudgetExceededError(string message, TimeSpan budget) : StoreError(message)
{
    public TimeSpan Budget { get; } = budget;
}

/// <summary>
/// The store cannot be destroyed while its bot is enabled. Disabling first is the whole guard: destroying a
/// store beneath a serving bot leaves every subsequent statement failing with no way back.
/// </summary>
public sealed class StoreInUseError(string message, long botId) : StoreError(message)
{
    public long BotId { get; } = botId;
}

/// <summary>No store exists for the named bot.</summary>
public sealed class StoreNotFoundError(string message) : StoreError(message);