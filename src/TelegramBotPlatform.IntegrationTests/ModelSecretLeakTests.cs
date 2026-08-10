using System.Collections;
using Microsoft.EntityFrameworkCore;
using TelegramBotPlatform.Persistence;
using TelegramBotPlatform.Persistence.Entities;

namespace TelegramBotPlatform.IntegrationTests;

/// <summary>
/// Drives a full exchange with a sentinel credential, a sentinel user message and a sentinel model answer,
/// then hunts for all three in the two places they must never reach: <b>any log line at any level</b>, and
/// <b>any column of any table the platform owns</b>.
/// <para>
/// The store half is the one that is easy to leave out, and it is not optional. A credential is encrypted
/// at rest, so its plaintext must not be findable in <c>ModelCredentials</c>; message content and model
/// answers are not stored at all, so they must not be findable anywhere. Both are swept by reflection over
/// every entity rather than by naming columns, so a column added later is covered without anyone
/// remembering to add it here.
/// </para>
/// <para>
/// The host runs at <c>Trace</c> for these tests. At the default level almost nothing is written, and a scan
/// over an empty log would pass by having nothing to find — which is the failure mode a leak test most
/// needs to avoid.
/// </para>
/// </summary>
public sealed class ModelSecretLeakTests
{
    private const string BotToken = "111:sentinel-bot-token";
    private const string SentinelCredential = "sk-SENTINEL-CREDENTIAL-MUST-NEVER-APPEAR";
    private const string SentinelMessage = "SENTINEL-USER-MESSAGE-MUST-NEVER-APPEAR";
    private const string SentinelAnswer = "SENTINEL-MODEL-ANSWER-MUST-NEVER-APPEAR";

    [Fact]
    public async Task AFullExchange_LeavesNoSentinel_InAnyLogLine()
    {
        var logs = new CapturingLoggerProvider();
        await using var platform = StartCapturing(logs);
        platform.RegisterBehavior(new ModelCallingBehavior());
        platform.Models.Answer(SentinelAnswer);
        await platform.Admin.SetPlatformCredentialOk(SentinelCredential);
        var bot = await platform.RegisterBot("Sentinel bot", ModelCallingBehavior.DefaultKey, BotToken);
        await platform.ConfigureModel(bot.Id, new BotModelSettings("gpt-4o-mini"));

        var replies = await bot.DeliverAndAwaitReply(SentinelMessage, TestContext.Current.CancellationToken);

        Assert.Equal([SentinelAnswer], replies);
        Assert.NotEmpty(logs.Lines);
        AssertNoSentinelIn(logs.Lines, "a captured log line");
    }

    [Fact]
    public async Task AFullExchange_LeavesNoSentinel_InAnyColumnOfAnyPlatformTable()
    {
        var logs = new CapturingLoggerProvider();
        await using var platform = StartCapturing(logs);
        platform.RegisterBehavior(new ModelCallingBehavior());
        platform.Models.Answer(SentinelAnswer);
        await platform.Admin.SetPlatformCredentialOk(SentinelCredential);
        var bot = await platform.RegisterBot("Sentinel bot", ModelCallingBehavior.DefaultKey, BotToken);
        await platform.ConfigureModel(bot.Id, new BotModelSettings("gpt-4o-mini"));
        await platform.Admin.SetBotCredentialOk(bot.Id, SentinelCredential);

        await bot.DeliverAndAwaitReply(SentinelMessage, TestContext.Current.CancellationToken);

        var stored = await ReadEveryStoredValue(platform);
        // Guards the guard. "No sentinel found" is only worth anything if the tables that would hold one
        // were actually read — a sweep that silently came back empty would pass while proving nothing, and
        // ModelCredentials is precisely the table this test exists for.
        Assert.NotEmpty(stored[nameof(ModelCredentialEntity)]);
        Assert.NotEmpty(stored[nameof(BotModelConfigurationEntity)]);
        Assert.NotEmpty(stored[nameof(BotRegistrationEntity)]);
        AssertNoSentinelIn(Everything(stored), "a stored column value");
    }

    [Fact]
    public async Task AFailedExchange_LeavesNoSentinel_Either()
    {
        // The failure path is where a credential is most likely to escape: a provider exception can carry
        // the request that produced it, and logging the exception object rather than its type and message
        // is the single easiest way to publish a key to a log sink.
        var logs = new CapturingLoggerProvider();
        await using var platform = StartCapturing(logs);
        platform.RegisterBehavior(new ModelCallingBehavior());
        await platform.Admin.SetPlatformCredentialOk(SentinelCredential);
        var bot = await platform.RegisterBot("Sentinel bot", ModelCallingBehavior.DefaultKey, BotToken);
        await platform.ConfigureModel(bot.Id, new BotModelSettings("gpt-4o-mini"));
        platform.Models.RejectCredentials();

        await bot.DeliverAndAwaitReply(SentinelMessage, TestContext.Current.CancellationToken);

        AssertNoSentinelIn(logs.Lines, "a captured log line");
        AssertNoSentinelIn(Everything(await ReadEveryStoredValue(platform)), "a stored column value");
    }

    private static PlatformTestHost StartCapturing(CapturingLoggerProvider logs) =>
        PlatformTestHost.Start(new PlatformTestSettings { LoggerProvider = logs, MinimumLogLevel = "Trace" });

    /// <summary>
    /// Every value in every row of every entity the platform maps, as searchable text, grouped by table.
    /// Reflection over the model rather than a hand-written column list, so this keeps covering tables and
    /// columns added later. Byte columns are read as UTF-8: what must not be findable is the
    /// <em>plaintext</em> inside them.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ReadEveryStoredValue(
        PlatformTestHost platform)
    {
        var byTable = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        await platform.InScope(async services =>
        {
            var context = services.GetRequiredService<PlatformDbContext>();

            foreach (var entityType in context.Model.GetEntityTypes())
            {
                var values = new List<string>();

                foreach (var row in await ToList(context, entityType.ClrType))
                {
                    values.AddRange(row.GetType()
                        .GetProperties()
                        .Select(property => Searchable(property.GetValue(row)))
                        .Where(value => value is not null)!);
                }

                byTable[entityType.ClrType.Name] = values;
            }
        });

        return byTable;
    }

    private static IReadOnlyList<string> Everything(IReadOnlyDictionary<string, IReadOnlyList<string>> byTable) =>
        byTable.Values.SelectMany(values => values).ToArray();

    private static async Task<IReadOnlyList<object>> ToList(PlatformDbContext context, Type clrType)
    {
        var query = (IQueryable)typeof(DbContext)
            .GetMethods()
            .Single(method => method.Name == nameof(DbContext.Set) && method.IsGenericMethod && method.GetParameters().Length == 0)
            .MakeGenericMethod(clrType)
            .Invoke(context, null)!;

        var rows = new List<object>();

        await foreach (var row in ((IAsyncEnumerable<object>)query).WithCancellation(TestContext.Current.CancellationToken))
        {
            rows.Add(row);
        }

        return rows;
    }

    private static string? Searchable(object? value) => value switch
    {
        null => null,
        byte[] bytes => System.Text.Encoding.UTF8.GetString(bytes),
        string text => text,
        IEnumerable enumerable and not string => string.Join(",", enumerable.Cast<object?>()),
        _ => value.ToString()
    };

    private static void AssertNoSentinelIn(IReadOnlyList<string> haystack, string what)
    {
        foreach (var sentinel in new[] { SentinelCredential, SentinelMessage, SentinelAnswer })
        {
            var hit = haystack.FirstOrDefault(value => value.Contains(sentinel, StringComparison.Ordinal));

            Assert.True(hit is null, $"Found \"{sentinel}\" in {what}: {hit}");
        }
    }
}