// Deliberately NOT `using System.Data` — it carries its own DataRow, which would collide with the seam's and
// make every use in this file ambiguous. IsolationLevel is qualified at its one use instead.
using Npgsql;

namespace TelegramBotPlatform.Infrastructure.Data;

/// <summary>
/// Bot stores on the platform's own Postgres: one schema per store, one role per store, and the isolation
/// enforced by what that role is permitted to reach.
/// <para>
/// <b>A role is not a credential.</b> Nothing is minted, encrypted, stored or rotated per bot — the platform's
/// single login role is a member of every store role and assumes one with <c>SET ROLE</c> for the duration of
/// an update. That is what lets per-connection authority exist without the per-bot credential the feature
/// deliberately does not have.
/// </para>
/// <para>
/// One mechanism answers four requirements at once: another bot's schema is not reachable, the
/// <c>platform</c> schema is revoked, the role holds no <c>CREATE</c> so runtime DDL fails by permission, and
/// none of it depends on reading the statement — so it holds for whatever a behavior submits.
/// </para>
/// <para>
/// Holds no policy: it translates its engine's error codes into a <see cref="StoreFailureKind"/> because only
/// it knows what <c>40001</c> or <c>42501</c> mean, and every decision made from that is
/// <see cref="BotDataService"/>'s.
/// </para>
/// </summary>
public sealed class PostgresBotStoreProvider : IBotStoreProvider, IAsyncDisposable
{
    /// <summary>
    /// Keyed on nothing in particular — every store change in this platform takes the same lock, because the
    /// thing being serialised is "one instance changing stores at a time", not "one package at a time".
    /// Transaction-scoped, so it releases on commit or rollback with no cleanup path to get wrong.
    /// </summary>
    private const long UpgradeLockKey = 0x_B07_5709_E;

    private readonly NpgsqlDataSource _dataSource;

    public PostgresBotStoreProvider(IOptions<PersistenceOptions> persistence) =>
        _dataSource = new NpgsqlDataSourceBuilder(persistence.Value.ConnectionString).Build();

    public StoreNames NewStore()
    {
        var suffix = Guid.NewGuid().ToString("n");

        return new StoreNames($"store_{suffix}", $"store_{suffix}_r");
    }

    public async Task<IStoreUpgradeSession> BeginUpgrade(CancellationToken cancellationToken)
    {
        var connection = await Open(cancellationToken);

        try
        {
            var transaction = await connection.BeginTransactionAsync(cancellationToken);

            await using (var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key);", connection, transaction))
            {
                command.Parameters.AddWithValue("key", UpgradeLockKey);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            return new UpgradeSession(connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async Task<IBotStoreSession> OpenSession(
        string schemaName, string roleName, CancellationToken cancellationToken)
    {
        var connection = await Open(cancellationToken);

        try
        {
            // The order matters: search_path is set while still the login role, because the store role is not
            // permitted to do very much at all — which is the point.
            await Run(connection, $"SET search_path TO {Quote(schemaName)};", cancellationToken);
            await Run(connection, $"SET ROLE {Quote(roleName)};", cancellationToken);

            return new StoreSession(connection);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async Task<long> MeasureFootprint(string schemaName, CancellationToken cancellationToken)
    {
        await using var connection = await Open(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT COALESCE(SUM(pg_total_relation_size(c.oid)), 0)::bigint
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND c.relkind IN ('r', 'm', 'i', 't');
            """,
            connection);

        command.Parameters.AddWithValue("schema", schemaName);

        return (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

    /// <summary>
    /// Identifiers are minted by <see cref="NewStore"/> from a GUID, so nothing external ever reaches this —
    /// but a quoted identifier that silently accepted a quote of its own would be the one place statement
    /// construction could go wrong, so the guard is here rather than assumed at the call sites.
    /// </summary>
    private static string Quote(string identifier)
    {
        if (identifier.Contains('"', StringComparison.Ordinal))
        {
            throw new ArgumentException($"Refusing to use \"{identifier}\" as an identifier.", nameof(identifier));
        }

        return $"\"{identifier}\"";
    }

    private async Task<NpgsqlConnection> Open(CancellationToken cancellationToken)
    {
        try
        {
            return await _dataSource.OpenConnectionAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw Translate(exception);
        }
    }

    private static async Task Run(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The engine's vocabulary translated into the platform's, and nothing more. Which of these counts
    /// against a bot's health, and which <c>DataError</c> a behavior sees, is decided in Application.
    /// </summary>
    internal static StoreFailureException Translate(Exception exception) => exception switch
    {
        PostgresException postgres => new StoreFailureException(
            postgres.SqlState switch
            {
                // serialization_failure, deadlock_detected
                "40001" or "40P01" => StoreFailureKind.Conflict,
                // insufficient_privilege and invalid_schema_name — the two shapes a revoked reach takes.
                // Note 42P01 (undefined_table) is deliberately NOT here: that is what a typo in the bot's own
                // schema produces, and reporting the behavior's own mistake as a boundary violation would put
                // a misleading warning in the operator's log on every one of them.
                "42501" or "3F000" => StoreFailureKind.OutOfBounds,
                // query_canceled — which, on a connection whose statement_timeout we set, means the deadline.
                "57014" => StoreFailureKind.TimedOut,
                // Connection and admin-shutdown classes.
                var state when state?.StartsWith("08", StringComparison.Ordinal) == true => StoreFailureKind.Unavailable,
                "57P01" or "57P02" or "57P03" => StoreFailureKind.Unavailable,
                _ => StoreFailureKind.StatementFailed
            },
            postgres.MessageText,
            postgres),

        NpgsqlException npgsql => new StoreFailureException(
            StoreFailureKind.Unavailable, npgsql.Message, npgsql),

        TimeoutException timeout => new StoreFailureException(StoreFailureKind.TimedOut, timeout.Message, timeout),

        _ => new StoreFailureException(StoreFailureKind.StatementFailed, exception.Message, exception)
    };

    /// <summary>One transaction across every store an upgrade touches, holding the advisory lock throughout.</summary>
    private sealed class UpgradeSession(NpgsqlConnection connection, NpgsqlTransaction transaction) : IStoreUpgradeSession
    {
        public async Task CreateStore(string schemaName, string roleName, CancellationToken cancellationToken)
        {
            var schema = Quote(schemaName);
            var role = Quote(roleName);

            // NOLOGIN is what keeps this a role rather than a credential: there is nothing to authenticate
            // with, and the platform's own login role reaches it only by membership.
            await Exec($"CREATE ROLE {role} NOLOGIN;", cancellationToken);
            await Exec($"GRANT {role} TO CURRENT_USER;", cancellationToken);
            await Exec($"CREATE SCHEMA {schema};", cancellationToken);

            // USAGE without CREATE: the role may read and write what the scripts made, and may not change the
            // shape of the store at runtime (FR-009). The scripts run as the owner, not as this role.
            await Exec($"GRANT USAGE ON SCHEMA {schema} TO {role};", cancellationToken);
            await Exec(
                $"ALTER DEFAULT PRIVILEGES IN SCHEMA {schema} GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO {role};",
                cancellationToken);
            await Exec(
                $"ALTER DEFAULT PRIVILEGES IN SCHEMA {schema} GRANT USAGE, SELECT ON SEQUENCES TO {role};",
                cancellationToken);

            // The platform's own tables, explicitly out of reach — the bot registry, the encrypted tokens and
            // the Data Protection key ring all live in there.
            await Exec($"REVOKE ALL ON SCHEMA {PlatformDbContext.Schema} FROM {role};", cancellationToken);
            await Exec($"REVOKE ALL ON ALL TABLES IN SCHEMA {PlatformDbContext.Schema} FROM {role};", cancellationToken);
            await Exec($"REVOKE ALL ON SCHEMA public FROM {role};", cancellationToken);

            await Exec(
                $"""
                 CREATE TABLE {schema}.__platform_storage_history (
                     "Version"   integer     NOT NULL PRIMARY KEY,
                     "Name"      text        NOT NULL,
                     "Checksum"  char(64)    NOT NULL,
                     "AppliedAt" timestamptz NOT NULL
                 );
                 """,
                cancellationToken);

            // The history is the platform's record of the store, not the behavior's: readable so a behavior
            // can see its own version, never writable.
            await Exec($"GRANT SELECT ON {schema}.__platform_storage_history TO {role};", cancellationToken);
        }

        public async Task DropStore(string schemaName, string roleName, CancellationToken cancellationToken)
        {
            await Exec($"DROP SCHEMA IF EXISTS {Quote(schemaName)} CASCADE;", cancellationToken);
            await Exec($"DROP ROLE IF EXISTS {Quote(roleName)};", cancellationToken);
        }

        public async Task<IReadOnlyList<AppliedScript>> ReadHistory(
            string schemaName, CancellationToken cancellationToken)
        {
            await using var command = new NpgsqlCommand(
                $"""
                 SELECT "Version", "Name", "Checksum"
                 FROM {Quote(schemaName)}.__platform_storage_history
                 ORDER BY "Version";
                 """,
                connection,
                transaction);

            var history = new List<AppliedScript>();

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                history.Add(new AppliedScript(reader.GetInt32(0), reader.GetString(1), reader.GetString(2).Trim()));
            }

            return history;
        }

        public async Task ApplyScript(
            string schemaName, StorageScript script, string checksum, CancellationToken cancellationToken)
        {
            // The script's own statements run with search_path pointed at the store, so an author writes
            // unqualified table names and cannot accidentally create anything anywhere else.
            await Exec($"SET LOCAL search_path TO {Quote(schemaName)};", cancellationToken);
            await Exec(script.Statements, cancellationToken);
            await Exec($"SET LOCAL search_path TO {PlatformDbContext.Schema};", cancellationToken);

            await using var record = new NpgsqlCommand(
                $"""
                 INSERT INTO {Quote(schemaName)}.__platform_storage_history ("Version", "Name", "Checksum", "AppliedAt")
                 VALUES (@version, @name, @checksum, now());
                 """,
                connection,
                transaction);

            record.Parameters.AddWithValue("version", script.Version);
            record.Parameters.AddWithValue("name", script.Name);
            record.Parameters.AddWithValue("checksum", checksum);

            await record.ExecuteNonQueryAsync(cancellationToken);
        }

        public Task Commit(CancellationToken cancellationToken) => transaction.CommitAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            // Disposing an uncommitted transaction rolls it back, which is exactly what every refusal path
            // above relies on — there is no explicit undo anywhere in the migrator.
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }

        private async Task Exec(string sql, CancellationToken cancellationToken)
        {
            try
            {
                await using var command = new NpgsqlCommand(sql, connection, transaction);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw Translate(exception);
            }
        }
    }

    /// <summary>One behavior-facing session, already constrained to one store for its whole life.</summary>
    private sealed class StoreSession(NpgsqlConnection connection) : IBotStoreSession
    {
        private NpgsqlTransaction? _transaction;

        public async Task<DataRows> Query(
            string statement,
            IReadOnlyDictionary<string, object?> values,
            TimeSpan timeout,
            int maxRows,
            CancellationToken cancellationToken)
        {
            await using var command = Command(statement, values, timeout);

            try
            {
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);

                var columns = new string[reader.FieldCount];
                for (var index = 0; index < reader.FieldCount; index++)
                {
                    columns[index] = reader.GetName(index);
                }

                var rows = new List<DataRow>();

                while (await reader.ReadAsync(cancellationToken))
                {
                    // Checked BEFORE materialising the row, so an oversized result costs one row of memory
                    // rather than all of them — the budget bounds the host, not just the answer.
                    if (rows.Count == maxRows)
                    {
                        throw new StoreFailureException(
                            StoreFailureKind.ResultTooLarge, $"The statement returned more than {maxRows} rows.");
                    }

                    var cells = new object?[reader.FieldCount];
                    for (var index = 0; index < reader.FieldCount; index++)
                    {
                        cells[index] = reader.IsDBNull(index) ? null : reader.GetValue(index);
                    }

                    rows.Add(new DataRow(columns, cells));
                }

                return new DataRows(columns, rows);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not StoreFailureException)
            {
                throw Translate(exception);
            }
        }

        public async Task<int> Execute(
            string statement,
            IReadOnlyDictionary<string, object?> values,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            await using var command = Command(statement, values, timeout);

            try
            {
                return await command.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw Translate(exception);
            }
        }

        /// <summary>
        /// <c>REPEATABLE READ</c>, not the default. A lone statement needs nothing — a concurrent
        /// <c>UPDATE … SET n = n + 1</c> blocks, re-reads and applies, and nothing is lost. The case this
        /// protects is read-then-write <em>inside</em> a unit, which under <c>READ COMMITTED</c> is a
        /// textbook lost update: the second write silently overwrites the first. Here it raises 40001, which
        /// becomes the conflict the behavior is told about.
        /// </summary>
        public async Task BeginTransaction(CancellationToken cancellationToken) =>
            _transaction = await connection.BeginTransactionAsync(
                System.Data.IsolationLevel.RepeatableRead, cancellationToken);

        public async Task CommitTransaction(CancellationToken cancellationToken)
        {
            if (_transaction is { } transaction)
            {
                try
                {
                    await transaction.CommitAsync(cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    throw Translate(exception);
                }
                finally
                {
                    await transaction.DisposeAsync();
                    _transaction = null;
                }
            }
        }

        public async Task RollbackTransaction(CancellationToken cancellationToken)
        {
            if (_transaction is { } transaction)
            {
                await transaction.RollbackAsync(cancellationToken);
                await transaction.DisposeAsync();
                _transaction = null;
            }
        }

        /// <summary>
        /// Returns everything the update was holding, whatever happened above: an open transaction rolled
        /// back, the connection's identity reset, and the connection returned to the pool. <c>RESET ROLE</c>
        /// matters more than it looks — a pooled connection handed back still wearing a store's role would
        /// carry that role into whichever bot borrowed it next.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (_transaction is { } transaction)
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch (Exception)
                {
                    // The connection is about to be discarded; a rollback that cannot happen changes nothing.
                }

                await transaction.DisposeAsync();
                _transaction = null;
            }

            try
            {
                await Run(connection, "RESET ROLE; RESET search_path;", CancellationToken.None);
            }
            catch (Exception)
            {
                // A connection that cannot be reset must not be reused, and disposing a broken one is how
                // Npgsql is told that.
            }

            await connection.DisposeAsync();
        }

        private NpgsqlCommand Command(string statement, IReadOnlyDictionary<string, object?> values, TimeSpan timeout)
        {
            var command = new NpgsqlCommand(statement, connection, _transaction)
            {
                CommandTimeout = (int)Math.Ceiling(timeout.TotalSeconds)
            };

            foreach (var (name, value) in values)
            {
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }

            return command;
        }
    }
}