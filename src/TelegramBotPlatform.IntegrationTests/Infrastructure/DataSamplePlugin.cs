namespace TelegramBotPlatform.IntegrationTests.Infrastructure;

/// <summary>
/// The repository's storage-backed sample behavior extension, as compiled bytes.
/// <para>
/// Uploaded through the admin API exactly as an operator would, for the same reason <see cref="SamplePlugin"/>
/// is: the extension path's correctness depends on reflection, a collectible <c>AssemblyLoadContext</c> and
/// type identity unifying across it. This feature adds to what must unify — <c>StorageScript</c> read back off
/// a plugin's <c>IBotBehavior</c> by the host's migrator, and the <c>Result&lt;DataRows&gt;</c> the seam hands
/// straight back across that boundary — and none of it is exercised by an in-process behavior.
/// </para>
/// </summary>
internal static class DataSamplePlugin
{
    public const string FileName = "CounterBehavior.dll";

    /// <summary>The behavior key the sample declares — a bot is assigned this once the package is loaded.</summary>
    public const string BehaviorKey = "counter";

    private static readonly Lazy<byte[]> _bytes = new(ReadFromTestOutput);

    /// <summary>The compiled package, byte for byte.</summary>
    public static byte[] Bytes => _bytes.Value;

    private static byte[] ReadFromTestOutput()
    {
        // Copied next to the test assembly by the ProjectReference in this project's .csproj.
        var path = Path.Combine(AppContext.BaseDirectory, FileName);

        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                $"The counter sample behavior extension was not found at \"{path}\". It is built and copied by "
                + "the ProjectReference to samples/CounterBehavior in TelegramBotPlatform.IntegrationTests.csproj.",
                path);
        }

        return File.ReadAllBytes(path);
    }
}