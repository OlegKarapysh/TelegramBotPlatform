namespace TelegramBotPlatform.Infrastructure.Plugins;

/// <summary>
/// Shares the platform SDK and Telegram.Bot assemblies from the host's default load context (so a
/// plugin's <see cref="IBotBehavior"/> instances unify with the host's interface type), resolving
/// everything else — the plugin's own private dependencies — from alongside the plugin DLL.
/// </summary>
internal sealed class PluginLoadContext : AssemblyLoadContext
{
    // FluentResults is here for the same type-identity reason as the other two, and it is easy to read past:
    // the model seam returns Result<ModelAnswer> ACROSS this boundary, so if a plugin's ALC ever resolved its
    // own FluentResults.dll the plugin's Result<T> would be a different type from the host's and the call
    // would fail at load with an error nobody diagnoses quickly. Today a single uploaded .dll has no
    // deps.json, so resolution falls through to the default ALC and unifies by accident — but the plugins
    // directory is documented as staging "so their private dependencies can be resolved from alongside
    // them", and the moment a package ships with its dependencies that accident stops holding.
    private static readonly HashSet<string> _sharedAssemblyNames =
        ["TelegramBotPlatform.Public", "Telegram.Bot", "FluentResults"];

    private readonly AssemblyDependencyResolver _resolver;

    public PluginLoadContext(string pluginPath) : base(isCollectible: true)
    {
        _resolver = new AssemblyDependencyResolver(pluginPath);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name is not null && _sharedAssemblyNames.Contains(assemblyName.Name))
        {
            return null; // Fall back to the default ALC, unifying the type with the host's.
        }

        var resolvedPath = _resolver.ResolveAssemblyToPath(assemblyName);
        return resolvedPath is null ? null : LoadFromAssemblyPath(resolvedPath);
    }
}