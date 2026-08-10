using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;
using Npgsql;
using TelegramBotPlatform.Infrastructure.Data;
using TelegramBotPlatform.Persistence;
using TelegramBotPlatform.Persistence.Configurations;

namespace TelegramBotPlatform.IntegrationTests.Postgres;

/// <summary>
/// The opt-in gate for the tests that can only run against a real PostgreSQL.
/// <para>
/// <b>Why these exist at all.</b> Four of this feature's properties are Postgres-specific by construction and
/// cannot be observed on any in-process engine: permission-based isolation (FR-012), the platform schema being
/// revoked (FR-013), runtime DDL refused by privilege (FR-009), and a fleet upgrade being genuinely one
/// transaction (FR-019, FR-024). The offline suite proves the <em>properties</em> hold; only these prove the
/// <em>mechanism that ships</em> does.
/// </para>
/// <para>
/// <b>Why they skip themselves.</b> FR-033 requires the full suite to pass with no database server and no
/// container runtime, so these must not be part of it by default. Set <c>TBP_TEST_POSTGRES</c> to a connection
/// string to run them — see the README. A missing variable skips; a variable that is set but points at nothing
/// <b>fails</b>, because "I asked for these and got silence" is the one outcome that would let the four
/// properties quietly go unverified.
/// </para>
/// </summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute(
        [CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (!PostgresTestDatabase.IsConfigured)
        {
            Skip = PostgresTestDatabase.SkipReason;
        }
    }
}

/// <summary>The <see cref="TheoryAttribute"/> counterpart, gated identically.</summary>
public sealed class PostgresTheoryAttribute : TheoryAttribute
{
    public PostgresTheoryAttribute(
        [CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (!PostgresTestDatabase.IsConfigured)
        {
            Skip = PostgresTestDatabase.SkipReason;
        }
    }
}

/// <summary>
/// The real database these tests run against, and the pieces of the platform that sit directly on it.
/// <para>
/// Deliberately narrow: what is under test is <c>PostgresBotStoreProvider</c> and the production
/// <c>StorageMigrator</c> above it, so the catalog is a small in-memory stand-in rather than a second database
/// dependency. The catalog is not what any of these four properties turn on.
/// </para>
/// </summary>
internal static class PostgresTestDatabase
{
    public const string VariableName = "TBP_TEST_POSTGRES";

    public const string SkipReason =
        $"Set {VariableName} to a PostgreSQL connection string to run the tests that prove the shipped "
        + "isolation and atomicity mechanisms.";

    public static bool IsConfigured => !string.IsNullOrWhiteSpace(ConnectionString);

    public static string? ConnectionString => Environment.GetEnvironmentVariable(VariableName);

    public static PostgresBotStoreProvider Provider() =>
        new(Options.Create(new PersistenceOptions { ConnectionString = Required() }));

    public static async Task<NpgsqlConnection> Connect(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(Required());
        await connection.OpenAsync(cancellationToken);

        return connection;
    }

    /// <summary>
    /// Makes sure the <c>platform</c> schema exists with something in it. The provider's <c>REVOKE</c> on that
    /// schema is what FR-013 turns on, and it cannot revoke access to a schema that is not there — so a
    /// database that has never had migrations applied still exercises the real path.
    /// </summary>
    public static async Task EnsurePlatformSchema(CancellationToken cancellationToken)
    {
        await using var connection = await Connect(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
             CREATE SCHEMA IF NOT EXISTS "{PlatformDbContext.Schema}";
             CREATE TABLE IF NOT EXISTS "{PlatformDbContext.Schema}"."Bots" ("Id" BIGINT PRIMARY KEY);
             CREATE TABLE IF NOT EXISTS "{PlatformDbContext.Schema}"."DataProtectionKeys" ("Id" INT PRIMARY KEY);
             """;

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string Required() =>
        ConnectionString ?? throw new InvalidOperationException(SkipReason);
}