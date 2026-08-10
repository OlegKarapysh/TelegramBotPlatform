using System.Security.Cryptography;
using System.Text;

namespace TelegramBotPlatform.Application.Data;

/// <summary>
/// Validates a behavior's storage scripts as a <em>sequence</em>, and fingerprints each one.
/// <para>
/// The three structural rules are checked against the package alone, so an invalid sequence is refused on
/// upload before anything is stored and the behavior is never made available. The two historical rules —
/// no rewriting an applied script, no moving backwards — need a store to compare against and belong to
/// <see cref="StorageMigrator"/>.
/// </para>
/// </summary>
public static class ScriptSequence
{
    /// <summary>
    /// Checks that the scripts form a usable sequence and returns them in version order.
    /// <para>
    /// Versions must run 1, 2, 3… with no gaps. A gap would make "the highest version applied" stop meaning
    /// "everything up to here has run" — a store recorded at 3 could be missing 2 — and every comparison the
    /// migrator makes depends on that equivalence holding.
    /// </para>
    /// </summary>
    public static Result<IReadOnlyList<StorageScript>> Validate(IReadOnlyList<StorageScript> scripts)
    {
        if (scripts.Count == 0)
        {
            return Result.Ok<IReadOnlyList<StorageScript>>([]);
        }

        var ordered = scripts.OrderBy(script => script.Version).ToArray();

        for (var index = 0; index < ordered.Length; index++)
        {
            var script = ordered[index];
            var expected = index + 1;

            if (script.Version != expected)
            {
                return new InvalidScriptSequenceError(
                    ordered.Count(other => other.Version == script.Version) > 1
                        ? $"Storage script version {script.Version} appears more than once."
                        : $"Storage script versions must run from 1 with no gaps; expected {expected} but found "
                          + $"{script.Version}.");
            }

            if (string.IsNullOrWhiteSpace(script.Name))
            {
                return new InvalidScriptSequenceError($"Storage script version {script.Version} has no name.");
            }

            if (string.IsNullOrWhiteSpace(script.Statements))
            {
                return new InvalidScriptSequenceError(
                    $"Storage script \"{script.Name}\" (version {script.Version}) has no statements.");
            }
        }

        return Result.Ok<IReadOnlyList<StorageScript>>(ordered);
    }

    /// <summary>
    /// The script's fingerprint, over its statements only. This is what makes "the package changed a script
    /// a store already ran" detectable at all — a name or a version can stay identical while the statements
    /// underneath them change.
    /// </summary>
    public static string Checksum(StorageScript script) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(script.Statements)));
}