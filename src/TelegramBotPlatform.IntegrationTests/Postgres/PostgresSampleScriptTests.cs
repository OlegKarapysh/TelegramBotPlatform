using System.Reflection;

namespace TelegramBotPlatform.IntegrationTests.Postgres;

/// <summary>
/// Runs the shipped sample's own scripts and statements against real PostgreSQL, which is what catches
/// <b>dialect drift</b>.
/// <para>
/// FR-010 fixes PostgreSQL as the contract dialect, so a behavior author writes PostgreSQL. The offline suite
/// runs behavior scripts on SQLite, so the sample and the tests' own behaviors have to stay inside the subset
/// both engines accept. That constraint is invisible in both directions: a sample using <c>JSONB</c> or
/// <c>gen_random_uuid()</c> is <em>correct per the contract</em> and would fail the offline suite, while one
/// using something SQLite accepts and PostgreSQL does not would pass every offline test and fail the first
/// operator who deployed it. This file is the second half of that check.
/// </para>
/// <para>
/// The scripts are read off the compiled sample assembly rather than restated here — a copy would drift from
/// the thing it is supposed to be checking.
/// </para>
/// </summary>
public sealed class PostgresSampleScriptTests
{
    [PostgresFact]
    public async Task The_shipped_samples_scripts_run_on_postgresql()
    {
        await using var fixture = await PostgresStoreFixture.Create(TestContext.Current.CancellationToken);
        var scripts = SampleScripts();

        var store = await fixture.Store(1, 9200, scripts, TestContext.Current.CancellationToken);

        Assert.NotEmpty(scripts);
        var read = await fixture.Query(
            store, "SELECT user_id, hits FROM counters;", TestContext.Current.CancellationToken);
        Assert.True(read.IsSuccess, read.IsFailed ? read.Errors[0].Message : string.Empty);
    }

    [PostgresFact]
    public async Task The_shipped_samples_own_upsert_runs_on_postgresql()
    {
        await using var fixture = await PostgresStoreFixture.Create(TestContext.Current.CancellationToken);
        var store = await fixture.Store(1, 9201, SampleScripts(), TestContext.Current.CancellationToken);

        // The statement the sample actually issues, ON CONFLICT and all. It is in the portable subset, but "both
        // engines accept it" is a claim about two engines and only one of them is exercised offline.
        var bumped = await fixture.Query(
            store,
            """
            INSERT INTO counters (user_id, hits) VALUES (7, 1)
            ON CONFLICT (user_id) DO UPDATE SET hits = counters.hits + 1
            RETURNING hits;
            """,
            TestContext.Current.CancellationToken);

        Assert.True(bumped.IsSuccess, bumped.IsFailed ? bumped.Errors[0].Message : string.Empty);
        Assert.Equal(1L, bumped.Value[0].Get<long>("hits"));
    }

    /// <summary>
    /// The scripts the sample really ships, read off the built <c>CounterBehavior.dll</c> through the SDK
    /// interface — the same way the platform's own migrator reads them.
    /// </summary>
    private static IReadOnlyList<StorageScript> SampleScripts()
    {
        var path = Path.Combine(AppContext.BaseDirectory, DataSamplePlugin.FileName);
        Assert.True(File.Exists(path), $"the sample was not built to \"{path}\".");

        var behaviorType = Assembly.LoadFrom(path).GetExportedTypes()
            .Single(type => type.IsAssignableTo(typeof(IBotBehavior)) && !type.IsAbstract);
        var behavior = (IBotBehavior)Activator.CreateInstance(behaviorType)!;

        return behavior.StorageScripts;
    }
}