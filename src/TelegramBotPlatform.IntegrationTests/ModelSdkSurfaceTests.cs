using System.Reflection;

namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// What the plugin SDK hands a behavior, and — more to the point — what it does not.
/// <para>
/// A behavior extension references exactly one assembly, <c>TelegramBotPlatform.Public</c>, so "no
/// credential is reachable from behavior code" is meant to be a property of <em>where types live</em>
/// rather than a rule someone remembers. These tests pin that placement: the provider port and the
/// credential store are in Application, where a plugin cannot name them, and nothing reachable from
/// <see cref="IBotUpdateContext"/> carries a credential value.
/// </para>
/// <para>
/// <b>The known limit, recorded rather than papered over.</b> <c>IBotUpdateContext.Services</c> is the
/// host's whole container, so a determined extension can still resolve <c>PlatformDbContext</c> or
/// <c>ITokenProtector</c> by name and reach a credential that way. That is not what these tests claim to
/// prevent. Behavior extensions are trusted, un-sandboxed, operator-only code by design — vetting one is
/// the operator's job — so what is pinned here is the <em>surface</em>: the deliberate, discoverable API a
/// behavior is offered, which contains nothing credential-bearing and no way to name the things that are.
/// </para>
/// </summary>
public sealed class ModelSdkSurfaceTests
{
    private static readonly Assembly _pluginSdk = typeof(IBotUpdateContext).Assembly;

    [Fact]
    public void ThePluginSdk_DoesNotDeclareTheProviderPort_OrTheCredentialStore()
    {
        var exported = _pluginSdk.GetExportedTypes();

        // Not "is not public" — not present at all. A plugin's reference set is this one assembly, so a type
        // declared elsewhere is one it cannot write down, whatever the container would hand back.
        Assert.DoesNotContain(exported, type => type == typeof(IModelProvider));
        Assert.DoesNotContain(exported, type => type == typeof(IModelCredentialStore));
        Assert.NotEqual(_pluginSdk, typeof(IModelProvider).Assembly);
        Assert.NotEqual(_pluginSdk, typeof(IModelCredentialStore).Assembly);
    }

    [Fact]
    public void TheSeamAndItsWholeVocabulary_AreDeclaredInThePluginSdk()
    {
        var reachable = ReachableSdkTypes();

        // Everything a behavior touches to ask for a completion resolves from the one assembly it
        // references — no provider package, no second dependency — which is what the sample being buildable
        // against a single ProjectReference turns on.
        Assert.Contains(typeof(IModelCompletion), reachable);
        Assert.Contains(typeof(ModelRequest), reachable);
        Assert.Contains(typeof(ModelTurn), reachable);
        Assert.Contains(typeof(ModelAnswer), reachable);
        Assert.Contains(typeof(ModelUsage), reachable);
    }

    [Fact]
    public void NothingReachableFromTheUpdateContext_ExposesACredentialValue()
    {
        var properties = ReachableSdkTypes()
            .SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            .ToArray();

        var suspicious = properties
            .Where(property => LooksLikeASecret(property.Name) && CouldCarryOne(property.PropertyType))
            .Select(property => $"{property.DeclaringType?.Name}.{property.Name}")
            .ToArray();

        Assert.Empty(suspicious);
        // Guards the guard: the sweep really does reach string-valued properties, so a credential added to
        // the surface later would be caught rather than passing an empty search.
        Assert.Contains(properties, property => property.PropertyType == typeof(string));
        Assert.True(LooksLikeASecret("ApiKey") && CouldCarryOne(typeof(string)));
    }

    [Fact]
    public void TheSdk_NamesACredentialsScope_ButNeverItsValue()
    {
        // The counterpart to the test above, and the reason it is written about values rather than names: a
        // failure has to be able to say WHICH credential was rejected, because nothing verifies one when it
        // is set. Reporting the rung is the whole point; reporting the key would defeat it.
        var scope = typeof(InvalidCredentialError).GetProperty(nameof(InvalidCredentialError.Scope));

        Assert.NotNull(scope);
        Assert.Equal(typeof(CredentialScope), scope.PropertyType);
        Assert.True(typeof(CredentialScope).IsEnum);
    }

    /// <summary>
    /// Every plugin-SDK type transitively reachable from <see cref="IBotUpdateContext"/>'s members — the
    /// API a behavior can actually navigate. Types from other assemblies (Telegram's client,
    /// <c>IServiceProvider</c>) end the walk: they are not this SDK's surface to police.
    /// <para>
    /// The nine failure categories are seeded explicitly. A behavior genuinely receives them — it has to
    /// test the error it was handed to decide what to tell its user — but they hang off <c>Result</c>'s
    /// untyped error list rather than off any property, so a walk over member types alone would miss the
    /// one family of SDK types that carries data <em>about</em> a credential.
    /// </para>
    /// </summary>
    private static IReadOnlyList<Type> ReachableSdkTypes()
    {
        var seen = new HashSet<Type>();
        var pending = new Queue<Type>([typeof(IBotUpdateContext)]);

        foreach (var category in _pluginSdk.GetExportedTypes().Where(type => type.IsAssignableTo(typeof(ModelError))))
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

    private static bool LooksLikeASecret(string name) =>
        name.Contains("ApiKey", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Credential", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Secret", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Token", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Password", StringComparison.OrdinalIgnoreCase);

    /// <summary>A secret is a string or bytes. An enum naming <em>which</em> credential answered is not one.</summary>
    private static bool CouldCarryOne(Type type) => type == typeof(string) || type == typeof(byte[]);
}