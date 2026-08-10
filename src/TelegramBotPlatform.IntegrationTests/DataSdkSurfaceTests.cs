using System.Reflection;

namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// What the storage seam hands a behavior, and — the point of the file — what it does not.
/// <para>
/// A behavior extension references exactly one assembly, <c>TelegramBotPlatform.Public</c>, so "a behavior
/// cannot reach a connection string or a store that is not its own" is meant to be a property of <em>where
/// types live</em> rather than a rule someone remembers. These tests pin that placement: the store provider
/// port lives in Application where a plugin cannot name it, nothing reachable from
/// <see cref="IBotUpdateContext.Data"/> carries a connection string, host, database name or credential, and
/// the surface offers no way to build a statement out of caller-supplied values.
/// </para>
/// <para>
/// <b>The known limit, recorded rather than papered over</b>, exactly as <see cref="ModelSdkSurfaceTests"/>
/// records it. <c>IBotUpdateContext.Services</c> is the host's whole container, so a determined extension can
/// still resolve <c>PersistenceOptions</c> and read the platform connection string. FR-002 is scoped to the
/// seam for that reason and does not claim otherwise: behavior extensions are trusted, un-sandboxed,
/// operator-vetted code by design, and narrowing <c>Services</c> would break every plugin that legitimately
/// resolves one of its own dependencies.
/// </para>
/// </summary>
public sealed class DataSdkSurfaceTests
{
    private static readonly Assembly _pluginSdk = typeof(IBotUpdateContext).Assembly;

    [Fact]
    public void ThePluginSdk_DoesNotDeclareTheStoreProviderPort()
    {
        var exported = _pluginSdk.GetExportedTypes();

        // Not "is not public" — not present at all. A plugin's reference set is this one assembly, so a type
        // declared elsewhere is one it cannot write down, whatever the container would hand back.
        Assert.DoesNotContain(exported, type => type == typeof(IBotStoreProvider));
        Assert.DoesNotContain(exported, type => type == typeof(IBotStoreSession));
        Assert.NotEqual(_pluginSdk, typeof(IBotStoreProvider).Assembly);
        Assert.NotEqual(_pluginSdk, typeof(StorageMigrator).Assembly);
    }

    [Fact]
    public void TheSeamAndItsWholeVocabulary_AreDeclaredInThePluginSdk()
    {
        var reachable = ReachableSdkTypes();

        // Everything a behavior touches to store and read data resolves from the one assembly it references —
        // no driver package, no second dependency — which is what the sample being buildable against a single
        // ProjectReference turns on, and what SC-001 measures.
        Assert.Contains(typeof(IBotData), reachable);
        Assert.Contains(typeof(IBotDataUnit), reachable);
        Assert.Contains(typeof(DataRow), reachable);
        Assert.Contains(typeof(DataRows), reachable);
        Assert.Contains(typeof(StorageScript), reachable);
    }

    [Fact]
    public void NothingReachableFromTheSeam_ExposesAConnectionStringOrCredential()
    {
        var properties = ReachableSdkTypes()
            .SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            .ToArray();

        var suspicious = properties
            .Where(property => LooksLikeAConnection(property.Name) && CouldCarryOne(property.PropertyType))
            .Select(property => $"{property.DeclaringType?.Name}.{property.Name}")
            .ToArray();

        Assert.Empty(suspicious);
        // Guards the guard: the sweep really does reach string-valued properties, so a connection string added
        // to the surface later would be caught rather than passing an empty search.
        Assert.Contains(properties, property => property.PropertyType == typeof(string));
        Assert.True(LooksLikeAConnection("ConnectionString") && CouldCarryOne(typeof(string)));
    }

    [Fact]
    public void TheSeam_OffersNoWayToBuildAStatementFromValues()
    {
        var methods = typeof(IBotData).GetMethods()
            .Concat(typeof(IBotDataUnit).GetMethods())
            .ToArray();

        // FR-003 is a property of what this surface OMITS. No statement-only overload, no FormattableString
        // handler, no params object[] — so there is no shape in which a value could arrive as text. A test
        // asserting the positive (values are parameterised) could pass while an unsafe overload sat beside it.
        Assert.DoesNotContain(methods, method => method.GetParameters().Any(IsInterpolationShaped));
        Assert.All(
            methods.Where(method => method.Name is "Query" or "Execute"),
            method => Assert.Contains(
                method.GetParameters(),
                parameter => parameter.ParameterType == typeof(IReadOnlyDictionary<string, object?>)));
    }

    [Fact]
    public void TheSdkContract_StaysAtMajorVersionOne()
    {
        var major = BehaviorContractVersion.Current.Split('.')[0];

        Assert.Equal("1", major);
    }

    [Fact]
    public void StorageScripts_IsADefaultMember_SoAPreviousBuildStillCompilesAndReportsNoStorage()
    {
        var getter = typeof(IBotBehavior).GetProperty(nameof(IBotBehavior.StorageScripts))?.GetMethod;

        // Non-abstract on an interface means a default implementation, which is what makes adding the member
        // source- and binary-compatible: every behavior built against the previous contract keeps compiling and
        // answers "no scripts" (FR-007, FR-008).
        Assert.NotNull(getter);
        Assert.False(getter.IsAbstract);
        Assert.Empty(((IBotBehavior)new ScriptlessBehavior()).StorageScripts);
    }

    [Fact]
    public void TheSharedAssemblyList_IsUnchangedByThisFeature()
    {
        var shared = SharedAssemblyNames();

        // The decisive argument for parameterized statements over a typed object model: nothing new crosses the
        // load context, so no plugin is pinned to the host's version of a data-access library and upgrading one
        // is not a breaking SDK change. Read off the real field — a fourth entry added here would fail this.
        Assert.Equal(
            ["FluentResults", "Telegram.Bot", "TelegramBotPlatform.Public"],
            shared.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// The loader's shared-assembly list, read off the internal type. Reflection rather than a public accessor
    /// because the list is not API — but it <em>is</em> contract, so a change to it must fail a test rather than
    /// pass unnoticed.
    /// </summary>
    private static IReadOnlyCollection<string> SharedAssemblyNames()
    {
        var contextType = typeof(TelegramBotPlatform.Infrastructure.Data.DataOptions).Assembly
            .GetType("TelegramBotPlatform.Infrastructure.Plugins.PluginLoadContext");
        Assert.NotNull(contextType);

        var field = contextType
            .GetField("_sharedAssemblyNames", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);

        var names = field.GetValue(null) as IReadOnlyCollection<string>;
        Assert.NotNull(names);

        return names;
    }

    /// <summary>A behavior written before this feature existed: it does not mention storage at all.</summary>
    private sealed class ScriptlessBehavior : IBotBehavior
    {
        public string Key => "surface-scriptless";

        public string DisplayName => "Scriptless";

        public string ContractVersion => BehaviorContractVersion.Current;

        public Task HandleUpdate(IBotUpdateContext context, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    /// <summary>
    /// Every plugin-SDK type transitively reachable from the two interfaces a behavior meets — the one it
    /// <em>implements</em> and the one it is <em>handed</em>. Both are needed: the seam hangs off
    /// <see cref="IBotUpdateContext"/>, while the scripts that define a store hang off
    /// <see cref="IBotBehavior"/>. Types from other assemblies end the walk: they are not this SDK's surface
    /// to police.
    /// <para>
    /// The failure categories are seeded explicitly, for the reason <see cref="ModelSdkSurfaceTests"/> seeds
    /// theirs: a behavior genuinely receives them, but they hang off <c>Result</c>'s untyped error list rather
    /// than off any property, so a walk over member types alone would miss them.
    /// </para>
    /// </summary>
    private static IReadOnlyList<Type> ReachableSdkTypes()
    {
        var seen = new HashSet<Type>();
        var pending = new Queue<Type>([typeof(IBotUpdateContext), typeof(IBotBehavior)]);

        foreach (var category in _pluginSdk.GetExportedTypes().Where(type => type.IsAssignableTo(typeof(DataError))))
        {
            pending.Enqueue(category);
        }

        while (pending.TryDequeue(out var type))
        {
            if (type.IsGenericType)
            {
                type = type.GetGenericTypeDefinition();
            }

            if (type.Assembly != _pluginSdk || !seen.Add(type))
            {
                continue;
            }

            foreach (var next in MemberTypes(type))
            {
                pending.Enqueue(next);
            }
        }

        return [.. seen];
    }

    private static IEnumerable<Type> MemberTypes(Type type)
    {
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            yield return property.PropertyType;

            foreach (var argument in property.PropertyType.GetGenericArguments())
            {
                yield return argument;
            }
        }

        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            foreach (var argument in method.GetParameters().Select(parameter => parameter.ParameterType))
            {
                yield return argument;

                foreach (var generic in argument.GetGenericArguments())
                {
                    yield return generic;
                }
            }

            foreach (var generic in method.ReturnType.GetGenericArguments())
            {
                yield return generic;

                foreach (var nested in generic.GetGenericArguments())
                {
                    yield return nested;
                }
            }
        }
    }

    private static bool LooksLikeAConnection(string name) =>
        name.Contains("Connection", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Credential", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Password", StringComparison.OrdinalIgnoreCase)
        || name.Contains("ApiKey", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Host", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Database", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Schema", StringComparison.OrdinalIgnoreCase);

    private static bool CouldCarryOne(Type type) => type == typeof(string) || type == typeof(byte[]);

    /// <summary>
    /// The shapes through which caller text could become statement text: an interpolation handler, a
    /// <see cref="FormattableString"/>, or a loose object array standing in for named values.
    /// </summary>
    private static bool IsInterpolationShaped(ParameterInfo parameter) =>
        parameter.ParameterType == typeof(FormattableString)
        || parameter.ParameterType == typeof(object[])
        || parameter.ParameterType.Name.Contains("InterpolatedStringHandler", StringComparison.Ordinal);
}