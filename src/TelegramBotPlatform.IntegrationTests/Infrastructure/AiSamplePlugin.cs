namespace TelegramBotPlatform.IntegrationTests.Infrastructure;

/// <summary>
/// The repository's LLM-backed sample behavior extension, as compiled bytes.
/// <para>
/// Uploaded through the admin API exactly as an operator would, for the same reason
/// <see cref="SamplePlugin"/> is: the extension path's correctness depends on reflection, a collectible
/// <c>AssemblyLoadContext</c> and type identity unifying across it — and this feature adds new types to what
/// must unify, including the <c>Result&lt;ModelAnswer&gt;</c> the seam returns straight back across that
/// boundary.
/// </para>
/// </summary>
internal static class AiSamplePlugin
{
    public const string FileName = "AiChatBehavior.dll";

    /// <summary>The behavior key the sample declares — a bot is assigned this once the package is loaded.</summary>
    public const string BehaviorKey = "ai-chat";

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
                $"The AI sample behavior extension was not found at \"{path}\". It is built and copied by the "
                + "ProjectReference to samples/AiChatBehavior in TelegramBotPlatform.IntegrationTests.csproj.",
                path);
        }

        return File.ReadAllBytes(path);
    }
}