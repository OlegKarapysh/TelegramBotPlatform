using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace TelegramBotPlatform.IntegrationTests.Infrastructure;

/// <summary>
/// Bot stores on SQLite, one in-memory database per store, for the suite that must run with no database
/// server and no container runtime.
/// <para>
/// <b>A real engine, not a fake.</b> Scripts genuinely run, DDL genuinely applies, transactions genuinely
/// commit and roll back, and the sequencing above this is production code — which is what FR-033 means by
/// "the real seam and the real script sequencing rather than substitutes". The EF in-memory provider the rest
/// of the host is tested on cannot host a store at all: it supports neither raw SQL nor transactions.
/// </para>
/// <para>
/// <b>Four things it cannot reproduce</b>, and they are the reason <c>IntegrationTests/Postgres</c> exists:
/// </para>
/// <list type="number">
/// <item>Isolation holds here because each store is a separate database this provider never <c>ATTACH</c>es,
/// not because a role's reach is revoked. The property is the same; the mechanism that ships is not.</item>
/// <item>Runtime DDL cannot be refused — SQLite has no per-connection privilege to withhold, and
/// <c>Microsoft.Data.Sqlite</c> exposes no authorizer hook.</item>
/// <item>A fleet upgrade cannot be one transaction, because the stores are separate databases. It commits
/// them all at the end instead, which leaves a mixed-state window the Postgres path does not have.</item>
/// <item>The cross-instance lock is a process-local lock rather than an advisory lock in shared storage.</item>
/// </list>
/// </summary>
public sealed class SqliteBotStoreProvider : IBotStoreProvider, IAsyncDisposable
{
    // Serialises upgrades the way the Postgres advisory lock does, but only within this process — which is
    // all a single test host has.
    private readonly SemaphoreSlim _upgradeLock = new(1, 1);

    // The keep-alive connection per store. An in-memory SQLite database exists only while something holds a
    // connection to it, so dropping these is what actually destroys a store.
    private readonly ConcurrentDictionary<string, SqliteConnection> _stores = new(StringComparer.Ordinal);

    /// <summary>Fault injection, so tests can make storage fail or hang the way a real outage would.</summary>
    public StoreFaults Faults { get; } = new();

    public StoreNames NewStore()
    {
        var suffix = Guid.NewGuid().ToString("n");

        return new StoreNames($"store_{suffix}", $"store_{suffix}_r");
    }

    public async Task<IStoreUpgradeSession> BeginUpgrade(CancellationToken cancellationToken)
    {
        await Faults.BeforeUpgrade(cancellationToken);
        await _upgradeLock.WaitAsync(cancellationToken);

        return new UpgradeSession(this, _upgradeLock);
    }

    public async Task<IBotStoreSession> OpenSession(
        string schemaName, string roleName, CancellationToken cancellationToken)
    {
        await Faults.BeforeSession(schemaName, cancellationToken);

        var connection = new SqliteConnection(ConnectionString(schemaName));
        await connection.OpenAsync(cancellationToken);

        return new StoreSession(connection, schemaName, Faults);
    }

    public async Task<long> MeasureFootprint(string schemaName, CancellationToken cancellationToken)
    {
        if (!_stores.ContainsKey(schemaName))
        {
            return 0;
        }

        await using var connection = new SqliteConnection(ConnectionString(schemaName));
        await connection.OpenAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT (SELECT * FROM pragma_page_count()) * (SELECT * FROM pragma_page_size());";

        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    /// <summary>
    /// A store's applied history, read straight out of the store itself — the record the production migrator
    /// wrote inside the transaction that ran the DDL.
    /// <para>
    /// Test-only inspection, in the same spirit as reading the calls off a recording Telegram client. It exists
    /// so a test can show the sequencing really ran rather than inferring it from a version number the catalog
    /// also holds.
    /// </para>
    /// </summary>
    public async Task<IReadOnlyList<AppliedScript>> ReadAppliedHistory(
        string schemaName, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(ConnectionString(schemaName));
        await connection.OpenAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText =
            """SELECT "Version", "Name", "Checksum" FROM __platform_storage_history ORDER BY "Version";""";

        var history = new List<AppliedScript>();

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            history.Add(new AppliedScript(reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
        }

        return history;
    }

    /// <summary>Whether a store's database still exists — how a destroy is confirmed to have destroyed it.</summary>
    public bool Exists(string schemaName) => _stores.ContainsKey(schemaName);

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in _stores.Values)
        {
            await connection.DisposeAsync();
        }

        _stores.Clear();
        _upgradeLock.Dispose();
        SqliteConnection.ClearAllPools();
    }

    /// <summary>Shared cache is what lets a second connection reach the same in-memory database by name.</summary>
    private static string ConnectionString(string schemaName) =>
        $"Data Source={schemaName};Mode=Memory;Cache=Shared";

    internal static StoreFailureException Translate(Exception exception) => exception switch
    {
        SqliteException sqlite => new StoreFailureException(
            sqlite.SqliteErrorCode switch
            {
                // SQLITE_BUSY / SQLITE_LOCKED — SQLite serialises writers, so this is what a conflict looks
                // like here; on Postgres it arrives as 40001 from REPEATABLE READ instead.
                5 or 6 => StoreFailureKind.Conflict,
                _ => StoreFailureKind.StatementFailed
            },
            sqlite.Message,
            sqlite),

        _ => new StoreFailureException(StoreFailureKind.StatementFailed, exception.Message, exception)
    };

    private sealed class UpgradeSession(SqliteBotStoreProvider owner, SemaphoreSlim upgradeLock) : IStoreUpgradeSession
    {
        private readonly Dictionary<string, (SqliteConnection Connection, SqliteTransaction Transaction)> _open =
            new(StringComparer.Ordinal);

        private readonly List<string> _created = [];

        private bool _committed;

        public Task CreateStore(string schemaName, string roleName, CancellationToken cancellationToken)
        {
            // The keep-alive: an in-memory database lives exactly as long as a connection to it does.
            var keepAlive = new SqliteConnection(ConnectionString(schemaName));
            keepAlive.Open();

            owner._stores[schemaName] = keepAlive;
            _created.Add(schemaName);

            return Exec(
                schemaName,
                """
                CREATE TABLE __platform_storage_history (
                    "Version"   INTEGER NOT NULL PRIMARY KEY,
                    "Name"      TEXT    NOT NULL,
                    "Checksum"  TEXT    NOT NULL,
                    "AppliedAt" TEXT    NOT NULL
                );
                """,
                cancellationToken);
        }

        public async Task DropStore(string schemaName, string roleName, CancellationToken cancellationToken)
        {
            if (_open.Remove(schemaName, out var open))
            {
                await open.Transaction.DisposeAsync();
                await open.Connection.DisposeAsync();
            }

            if (owner._stores.TryRemove(schemaName, out var keepAlive))
            {
                await keepAlive.DisposeAsync();
            }
        }

        public async Task<IReadOnlyList<AppliedScript>> ReadHistory(
            string schemaName, CancellationToken cancellationToken)
        {
            var (connection, transaction) = await Open(schemaName, cancellationToken);

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """SELECT "Version", "Name", "Checksum" FROM __platform_storage_history ORDER BY "Version";""";

            var history = new List<AppliedScript>();

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                history.Add(new AppliedScript(reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
            }

            return history;
        }

        public async Task ApplyScript(
            string schemaName, StorageScript script, string checksum, CancellationToken cancellationToken)
        {
            await StoreFaults.Apply(owner.Faults, cancellationToken);

            await Exec(schemaName, script.Statements, cancellationToken);

            var (connection, transaction) = await Open(schemaName, cancellationToken);

            await using var record = connection.CreateCommand();
            record.Transaction = transaction;
            record.CommandText =
                """
                INSERT INTO __platform_storage_history ("Version", "Name", "Checksum", "AppliedAt")
                VALUES ($version, $name, $checksum, datetime('now'));
                """;
            record.Parameters.AddWithValue("$version", script.Version);
            record.Parameters.AddWithValue("$name", script.Name);
            record.Parameters.AddWithValue("$checksum", checksum);

            await record.ExecuteNonQueryAsync(cancellationToken);
        }

        /// <summary>
        /// Commits every store's transaction at the end. <b>Not</b> the single transaction the Postgres path
        /// gets — the stores are separate databases — so a failure part way through this loop leaves a mixed
        /// outcome. That window is exactly what <c>PostgresUpgradeTests</c> exists to cover.
        /// </summary>
        public async Task Commit(CancellationToken cancellationToken)
        {
            foreach (var (connection, transaction) in _open.Values)
            {
                await transaction.CommitAsync(cancellationToken);
                await transaction.DisposeAsync();
                await connection.DisposeAsync();
            }

            _open.Clear();
            _committed = true;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var (connection, transaction) in _open.Values)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                await transaction.DisposeAsync();
                await connection.DisposeAsync();
            }

            _open.Clear();

            if (!_committed)
            {
                // A rolled-back creation must leave nothing behind: dropping the keep-alive is what makes the
                // in-memory database actually cease to exist, since no transaction covered its creation.
                foreach (var schemaName in _created)
                {
                    if (owner._stores.TryRemove(schemaName, out var keepAlive))
                    {
                        await keepAlive.DisposeAsync();
                    }
                }
            }

            upgradeLock.Release();
        }

        private async Task Exec(string schemaName, string sql, CancellationToken cancellationToken)
        {
            var (connection, transaction) = await Open(schemaName, cancellationToken);

            try
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;

                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw Translate(exception);
            }
        }

        private async Task<(SqliteConnection Connection, SqliteTransaction Transaction)> Open(
            string schemaName, CancellationToken cancellationToken)
        {
            if (_open.TryGetValue(schemaName, out var existing))
            {
                return existing;
            }

            var connection = new SqliteConnection(ConnectionString(schemaName));
            await connection.OpenAsync(cancellationToken);

            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            return _open[schemaName] = (connection, transaction);
        }
    }

    private sealed class StoreSession(SqliteConnection connection, string schemaName, StoreFaults faults)
        : IBotStoreSession
    {
        private SqliteTransaction? _transaction;

        public async Task<DataRows> Query(
            string statement,
            IReadOnlyDictionary<string, object?> values,
            TimeSpan timeout,
            int maxRows,
            CancellationToken cancellationToken)
        {
            await faults.BeforeStatement(schemaName, timeout, cancellationToken);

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
            await faults.BeforeStatement(schemaName, timeout, cancellationToken);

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

        // SQLite serialises writers itself, so a conflicting unit surfaces as SQLITE_BUSY rather than the
        // 40001 REPEATABLE READ raises on Postgres. Different signal, same contract: WriteConflictError.
        public async Task BeginTransaction(CancellationToken cancellationToken) =>
            _transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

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
                    // Already lost; the connection is going anyway.
                }

                await transaction.DisposeAsync();
                _transaction = null;
            }

            await connection.DisposeAsync();
        }

        private SqliteCommand Command(string statement, IReadOnlyDictionary<string, object?> values, TimeSpan timeout)
        {
            var command = connection.CreateCommand();
            command.CommandText = statement;
            command.Transaction = _transaction;
            command.CommandTimeout = (int)Math.Ceiling(timeout.TotalSeconds);

            foreach (var (name, value) in values)
            {
                // '@' because that is the marker the contract's dialect uses and Microsoft.Data.Sqlite
                // accepts it too — so a script in the portable subset binds identically on both engines.
                command.Parameters.AddWithValue($"@{name}", value ?? DBNull.Value);
            }

            return command;
        }
    }
}

/// <summary>
/// Makes storage fail the way an outage would, so the containment tests have something to contain. The
/// platform has no such hook — this is the test seam, in the same spirit as
/// <c>RecordingBotClientRegistry.FailEvery</c>.
/// </summary>
public sealed class StoreFaults
{
    /// <summary>When set, opening a session throws this kind of failure.</summary>
    public StoreFailureKind? SessionFailure { get; set; }

    /// <summary>
    /// When set, opening an upgrade transaction throws this kind of failure — the outage a store cannot be
    /// created or upgraded through, as distinct from one a statement cannot run through.
    /// </summary>
    public StoreFailureKind? UpgradeFailure { get; set; }

    /// <summary>When set, every statement throws this kind of failure.</summary>
    public StoreFailureKind? StatementFailure { get; set; }

    /// <summary>When set, every statement outlives its own timeout — the hang the budget has to abandon.</summary>
    public bool HangStatements { get; set; }

    /// <summary>When set, applying a script throws — the failing upgrade every rollback test needs.</summary>
    public bool FailScripts { get; set; }

    /// <summary>
    /// The stores a fault applies to, when it should apply to some and not others.
    /// <para>
    /// This is what a containment test actually needs: "one bot's storage is broken" is a different claim from
    /// "storage is broken", and a fault that hit every store would make the second one masquerade as the first.
    /// Empty means the fault applies to every store.
    /// </para>
    /// </summary>
    public HashSet<string> OnlyForSchemas { get; } = new(StringComparer.Ordinal);

    internal async Task BeforeSession(string schemaName, CancellationToken cancellationToken)
    {
        if (SessionFailure is { } kind && Applies(schemaName))
        {
            await Task.Yield();

            throw new StoreFailureException(kind, "Injected: the store could not be opened.");
        }
    }

    internal async Task BeforeUpgrade(CancellationToken cancellationToken)
    {
        if (UpgradeFailure is { } kind)
        {
            await Task.Yield();

            throw new StoreFailureException(kind, "Injected: the upgrade transaction could not be opened.");
        }
    }

    internal async Task BeforeStatement(string schemaName, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!Applies(schemaName))
        {
            return;
        }

        if (HangStatements)
        {
            // Sleeps past its own budget and then reports the timeout the platform would have observed. The
            // token still wins, so a cancelled update abandons this rather than waiting it out.
            await Task.Delay(timeout + TimeSpan.FromMilliseconds(200), cancellationToken);

            throw new StoreFailureException(StoreFailureKind.TimedOut, "Injected: the statement did not finish.");
        }

        if (StatementFailure is { } kind)
        {
            await Task.Yield();

            throw new StoreFailureException(kind, "Injected: the statement failed.");
        }
    }

    internal static async Task Apply(StoreFaults faults, CancellationToken cancellationToken)
    {
        if (faults.FailScripts)
        {
            await Task.Yield();

            throw new StoreFailureException(StoreFailureKind.StatementFailed, "Injected: the script failed.");
        }
    }

    private bool Applies(string schemaName) =>
        OnlyForSchemas.Count == 0 || OnlyForSchemas.Contains(schemaName);
}