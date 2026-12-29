using System.Data;
using System.Diagnostics;
using System.Net;
using MeowQuery.Core;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Connectors;
using MeowQuery.Core.Masking;
using MeowQuery.Core.Results;
using MeowQuery.Core.Sql;
using MeowQuery.Core.Tools;
using Npgsql;
using Npgsql.Schema;
using NpgsqlTypes;

namespace MeowQuery.Connectors.PostgreSql;

public sealed class PostgresConnector(SourceConfig source, DefaultsConfig defaults) : IDbConnector
{
    /// <summary>The first id of what users create. The types below it are the same on every server, and Npgsql knows them.</summary>
    private const uint FirstUserId = 16384;
    private static readonly TimeSpan TypesLifetime = TimeSpan.FromMinutes(1);
    private readonly string _connectionString = ConnectionString(source, defaults);
    private readonly PostgresMasking _masked = new();
    private volatile UserTypes _types = new(0, []);
    private volatile Tables _tables = new(0, []);

    /// <summary>Npgsql would cut the SQL at ';' with a lexer of its own, which reads some strings differently from the server.
    /// Without that, the server itself refuses a text with two statements.</summary>
    static PostgresConnector() => AppContext.SetSwitch("Npgsql.EnableSqlRewriting", false);

    /// <summary>Whether the driver takes the source's settings, a raw ConnectionString above all. Doesn't connect.</summary>
    public static bool Accepts(SourceConfig source, DefaultsConfig defaults)
    {
        try
        {
            using var connection = new NpgsqlConnection(ConnectionString(source, defaults));
            return true;
        }
        catch (Exception e) when (e is ArgumentException or FormatException or OverflowException or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }

    public async Task CheckAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A superuser, or a right on any table, a column's included.</summary>
    public async Task<string?> WritableAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            SELECT CASE
                WHEN (SELECT rolsuper FROM pg_catalog.pg_roles WHERE rolname = current_user) THEN 'everything (it is a superuser)'
                WHEN EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                    WHERE c.relkind IN ('r', 'p', 'v', 'f') AND c.relpersistence <> 't' AND n.nspname NOT IN ('pg_catalog', 'information_schema', 'pg_toast')
                        AND has_schema_privilege(n.oid, 'USAGE')
                        AND (has_table_privilege(c.oid, 'INSERT, UPDATE, DELETE, TRUNCATE') OR has_any_column_privilege(c.oid, 'INSERT, UPDATE'))) THEN 'at least one table'
            END
            """, connection);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    public async Task<ToolResponse> ExecuteAsync(ExecuteRequest request, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var formatter = new ResultFormatter(source.Id, request.MaxRows, request.MaxResponseChars, request.Masking);
        connection.Notice += (_, e) => formatter.AddMessage(request.Strict?.Redact(e.Notice.MessageText) ?? e.Notice.MessageText);
        // One time limit for the whole call.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(defaults.QueryTimeout));
        var watch = Stopwatch.StartNew();
        var reads = request.Statements.Select(s => s.OnlyReads(SqlDialect.PostgreSql)).ToList();
        // What any other call leaves in its session (locks, SET ROLE, temporary tables) must not wait in the pool: Npgsql resets
        // a connection only when it is used again.
        var clean = request.ReadOnly || reads.All(r => r);
        var done = 0;
        var keep = false;
        try
        {
            request.Strict?.Use(await _masked.ReadAsync(connection, request.Strict, deadline.Token).ConfigureAwait(false));
            if (request.ReadOnly) await RunReadOnlyAsync().ConfigureAwait(false);
            else await RunAsync().ConfigureAwait(false);
            keep = clean;
            return formatter.Complete();
        }
        catch (Exception e) when (e is OperationCanceledException || deadline.IsCancellationRequested || IsStatementTimeout(e))
        {
            ct.ThrowIfCancellationRequested();
            throw new ToolException(ErrorCodes.Timeout, $"The query took longer than {defaults.QueryTimeout} s and was cancelled.{KeptWork()}");
        }
        catch (PostgresException e) when (!IsFatal(e))
        {
            // RunReadOnlyAsync has cleaned up. Npgsql itself closes the connection after some errors, such as a $1 with no value.
            keep = request.ReadOnly && connection.State == ConnectionState.Open;
            throw new ToolException(ErrorCodes.Execution, $"{Describe(e, request.Statements[done].Text)}{Position()}{KeptWork()}", e);
        }
        catch (NpgsqlException e)
        {
            throw new ToolException(ErrorCodes.SourceUnavailable, $"The connection to source '{source.Id}' was lost: {Describe(e)}{KeptWork()}", e);
        }
        catch (ToolException e) when (e.Code == ErrorCodes.MaskingViolation && done > 0 && !request.ReadOnly)
        {
            throw new ToolException(e.Code, e.Message.Replace(" Nothing was executed.", "", StringComparison.Ordinal) + Position() + KeptWork());
        }
        catch (NotSupportedException e)
        {
            throw new ToolException(ErrorCodes.Execution, $"COPY to or from the client is not supported. Use SELECT or INSERT.{Position()}{KeptWork()}", e);
        }
        finally
        {
            if (!keep) NpgsqlConnection.ClearPool(connection);
        }

        async Task RunAsync()
        {
            var transaction = false;
            foreach (var statement in request.Statements)
            {
                // The statement before may have made a view, say. Transaction control and SET change no catalog, and re-reading it
                // between BEGIN and SET TRANSACTION ISOLATION LEVEL would make that fail with 25001 (spike C6).
                if (done > 0 && !reads[done - 1] && !IsCatalogStable(request.Statements[done - 1]))
                    request.Strict?.Renew(await _masked.ReadAsync(connection, request.Strict, deadline.Token).ConfigureAwait(false));
                transaction |= statement.Tokens[0].Is("BEGIN") || statement.Tokens[0].Is("START");
                // Stopping a statement ends its transaction, so one that writes, or that runs in the user's own, goes to its end.
                var number = done;
                await RunStatementAsync(connection, statement, formatter, async session =>
                    reads[number] && !transaction && await OnlyReadsAsync(session, statement, deadline.Token).ConfigureAwait(false), request, deadline.Token).ConfigureAwait(false);
                // It may have renamed a column.
                if (!reads[done]) _tables = new Tables(0, []);
                if (transaction && !reads[done]) transaction = await InTransactionAsync(connection, deadline.Token).ConfigureAwait(false);
                done++;
            }
            if (clean) await RunCommandAsync(connection, "SELECT pg_catalog.pg_advisory_unlock_all()", deadline.Token).ConfigureAwait(false);
            if (!transaction) return;
            await RunCommandAsync(connection, "ROLLBACK", deadline.Token).ConfigureAwait(false);
            formatter.AddMessage("MeowQuery: the transaction was still open at the end of the call, so it was rolled back. Put BEGIN and COMMIT in one call.");
        }

        // Each statement has a transaction of its own: stopping a long result ends it, and nothing a statement does to its
        // transaction reaches the next one.
        async Task RunReadOnlyAsync()
        {
            foreach (var statement in request.Statements)
            {
                await RunCommandAsync(connection, "BEGIN TRANSACTION READ ONLY", deadline.Token).ConfigureAwait(false);
                try
                {
                    await RunStatementAsync(connection, statement, formatter, _ => Task.FromResult(true), request, deadline.Token).ConfigureAwait(false);
                }
                catch (PostgresException e) when (!IsFatal(e) && !deadline.IsCancellationRequested)
                {
                    if (connection.State == ConnectionState.Open) await RollbackAsync(deadline.Token).ConfigureAwait(false);
                    throw;
                }
                await RollbackAsync(deadline.Token).ConfigureAwait(false);
                done++;
            }
        }

        // A lock taken by a function of the user's own outlives the transaction, and would wait in the pool.
        async Task RollbackAsync(CancellationToken token)
        {
            await using var batch = new NpgsqlBatch(connection) { Timeout = 0, BatchCommands = { new("ROLLBACK"), new("SELECT pg_catalog.pg_advisory_unlock_all()") } };
            await batch.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        // The server's own limit, or one that the SQL has set: that one is an ordinary error.
        bool IsStatementTimeout(Exception e) => e is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled } && watch.Elapsed.TotalSeconds >= defaults.QueryTimeout;

        string Position() => request.Statements.Count > 1 ? $" (statement {done + 1} of {request.Statements.Count})" : "";

        string KeptWork() => !request.ReadOnly && done > 0
            ? $" The {done} statement(s) before it ran, and what they wrote is kept unless it was in an open transaction."
            : "";
    }

    /// <summary>Spike S3. Estimated: EXPLAIN in a READ ONLY transaction, which runs nothing and still takes a plan of a write.
    /// Actual: EXPLAIN ANALYZE in a read-write one that is rolled back; it returns no rows of the query.</summary>
    public async Task<ExplainResult> ExplainAsync(ExplainRequest request, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var messages = new List<string>();
        connection.Notice += (_, e) => messages.Add(e.Notice.MessageText);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(defaults.QueryTimeout));
        var watch = Stopwatch.StartNew();
        var sql = (request.Analyze ? "EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " : "EXPLAIN (FORMAT JSON) ") + request.Statement.Text;
        var keep = false;
        try
        {
            if (request.Strict is { } strict)
            {
                strict.Use(await _masked.ReadAsync(connection, strict, deadline.Token).ConfigureAwait(false));
                strict.Check(request.Statement);
            }
            await RunCommandAsync(connection, request.Analyze ? "BEGIN" : "BEGIN TRANSACTION READ ONLY", deadline.Token).ConfigureAwait(false);
            var plans = new List<string>();
            try
            {
                await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 0, AllResultTypesAreUnknown = true };
                await using var reader = await command.ExecuteReaderAsync(deadline.Token).ConfigureAwait(false);
                while (await reader.ReadAsync(deadline.Token).ConfigureAwait(false)) plans.Add(reader.GetString(0));
            }
            finally
            {
                // After an error too, when the session is still there, so that it can go back to the pool.
                if (connection.State == ConnectionState.Open && !deadline.IsCancellationRequested)
                {
                    try
                    {
                        await using var batch = new NpgsqlBatch(connection) { Timeout = 0, BatchCommands = { new("ROLLBACK"), new("SELECT pg_catalog.pg_advisory_unlock_all()") } };
                        await batch.ExecuteNonQueryAsync(deadline.Token).ConfigureAwait(false);
                        keep = true;
                    }
                    catch (Exception e) when (e is NpgsqlException or OperationCanceledException)
                    {
                        // The error that brought us here is the one to report.
                    }
                }
            }
            return new ExplainResult("json", plans, messages);
        }
        catch (Exception e) when (e is OperationCanceledException || deadline.IsCancellationRequested
            || e is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled } && watch.Elapsed.TotalSeconds >= defaults.QueryTimeout)
        {
            ct.ThrowIfCancellationRequested();
            throw new ToolException(ErrorCodes.Timeout, $"The plan took longer than {defaults.QueryTimeout} s and was cancelled.");
        }
        catch (PostgresException e) when (!IsFatal(e))
        {
            // Npgsql itself closes the connection after some errors, such as a $1 with no value (S3).
            var advice = e.SqlState == PostgresErrorCodes.InsufficientPrivilege && !request.Analyze
                && request.Statement.Tokens.Any(t => t.Is("INSERT") || t.Is("UPDATE") || t.Is("DELETE") || t.Is("MERGE"))
                ? " A plan of a write needs the right to make that write, even though nothing runs."
                : "";
            throw new ToolException(ErrorCodes.Execution, Describe(e, sql) + advice, e);
        }
        catch (NpgsqlException e)
        {
            throw new ToolException(ErrorCodes.SourceUnavailable, $"The connection to source '{source.Id}' was lost: {Describe(e)}", e);
        }
        finally
        {
            if (!keep) NpgsqlConnection.ClearPool(connection);
        }
    }

    private static async Task RunCommandAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Asks with a savepoint, which only a transaction can have. The server's own warnings may be turned off.</summary>
    private static async Task<bool> InTransactionAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        try
        {
            await RunCommandAsync(connection, "SAVEPOINT meowquery_check", ct).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.NoActiveSqlTransaction)
        {
            return false;
        }
        await RunCommandAsync(connection, "RELEASE SAVEPOINT meowquery_check", ct).ConfigureAwait(false);
        return true;
    }

    /// <param name="mayStop">Asked at the row limit, with the server's process id for the session: whether to cancel the rest.</param>
    private async Task RunStatementAsync(NpgsqlConnection connection, SqlStatement statement, ResultFormatter formatter, Func<int, Task<bool>> mayStop, ExecuteRequest request, CancellationToken ct)
    {
        var strict = request.Strict?.Check(statement);
        var session = connection.ProcessID;
        // The server writes every value as text: .NET has no type for many of them (numeric NaN, interval, composites).
        await using var command = new NpgsqlCommand(statement.Text, connection) { CommandTimeout = 0, AllResultTypesAreUnknown = true };
        var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var stopped = false;
        try
        {
            if (reader.FieldCount == 0) formatter.AddAffected(statement.Text, reader.RecordsAffected >= 0 ? reader.RecordsAffected : null);
            else if (await formatter.AddRowsAsync(statement.Text, reader, ct, PostgresCells.For(reader, await UserTypesAsync(reader, ct).ConfigureAwait(false)),
                request.Masking is not null ? await OriginsAsync(reader, ct).ConfigureAwait(false) : null, strict).ConfigureAwait(false))
            {
                if (await mayStop(session).ConfigureAwait(false)) stopped = true;
                else while (await reader.ReadAsync(ct).ConfigureAwait(false)) { }
            }
        }
        finally
        {
            if (stopped) command.Cancel();
            try
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }
            catch (PostgresException e) when (stopped && e.SqlState == PostgresErrorCodes.QueryCanceled)
            {
                // As asked.
            }
        }
    }

    /// <summary>A SELECT can write, through a function that the SQL may not even show (in a view, behind an operator). So the server
    /// is asked, on a connection of its own, while the statement waits: has it written so far, and could a function that it
    /// names still do so? Not knowing counts as writing.</summary>
    private async Task<bool> OnlyReadsAsync(int session, SqlStatement statement, CancellationToken ct)
    {
        var tokens = statement.Tokens;
        var names = tokens.Where((t, i) => t.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName && i + 1 < tokens.Count && tokens[i + 1].IsSymbol('(')).Select(t => t.Text).Distinct().ToArray();
        var only = false;
        await AsideAsync("""
            SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_stat_activity WHERE pid = $1 AND state = 'active' AND backend_xid IS NULL)
                AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_proc WHERE provolatile = 'v' AND pronamespace <> 'pg_catalog'::regnamespace
                    AND lower(proname::text COLLATE "default") IN (SELECT lower(name COLLATE "default") FROM unnest($2::text[]) name))
            """, [new NpgsqlParameter<int> { TypedValue = session }, new NpgsqlParameter<string[]> { TypedValue = names }], r => only = r.GetBoolean(0), ct).ConfigureAwait(false);
        return only;
    }

    /// <summary>What the result's types are, for those that users made. Npgsql lists them only when it first connects, and a
    /// migration may have made some since. Not kept for long: a database made again uses the same ids for other types.</summary>
    private async Task<IReadOnlyDictionary<uint, CellType>> UserTypesAsync(NpgsqlDataReader reader, CancellationToken ct)
    {
        var ids = Enumerable.Range(0, reader.FieldCount).Select(reader.GetDataTypeOID).Where(id => id >= FirstUserId).Distinct().ToArray();
        var known = _types;
        if (ids.Length == 0) return known.ById;
        if (Stopwatch.GetElapsedTime(known.ReadAt) >= TypesLifetime) known = new UserTypes(Stopwatch.GetTimestamp(), []);
        if (ids.All(known.ById.ContainsKey)) return known.ById;
        var found = new Dictionary<uint, CellType>(known.ById);
        await AsideAsync("""
            WITH RECURSIVE x AS (
                SELECT oid AS id, typcategory = 'A' AND typelem <> 0 AS is_array, CASE WHEN typcategory = 'A' AND typelem <> 0 THEN typelem ELSE oid END AS type
                FROM pg_catalog.pg_type WHERE oid = ANY ($1)
                UNION ALL
                SELECT x.id, x.is_array, t.typbasetype FROM x JOIN pg_catalog.pg_type t ON t.oid = x.type WHERE t.typtype = 'd')
            SELECT x.id, x.is_array, t.typname::text, t.typdelim::text FROM x JOIN pg_catalog.pg_type t ON t.oid = x.type WHERE t.typtype <> 'd'
            """, [new NpgsqlParameter<uint[]> { TypedValue = ids, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Oid }],
            r => found[r.GetFieldValue<uint>(0)] = new CellType(r.GetString(2), r.GetBoolean(1), r.GetString(3)[0]), ct).ConfigureAwait(false);
        _types = known with { ById = found };
        return found;
    }

    private sealed record UserTypes(long ReadAt, Dictionary<uint, CellType> ById);

    /// <summary>Which table and column each result column shows (spike S4). The server sends their ids with the result; the names
    /// are read once a minute at most. Null for a column whose table could not be looked up, so that it is hidden.</summary>
    private async Task<List<IReadOnlyList<ColumnOrigin>?>> OriginsAsync(NpgsqlDataReader reader, CancellationToken ct)
    {
        var columns = (await reader.GetColumnSchemaAsync(ct).ConfigureAwait(false)).Cast<NpgsqlDbColumn>().Select(c => (Table: c.TableOID, Column: c.ColumnAttributeNumber ?? 0)).ToList();
        var ids = columns.Select(c => c.Table).Where(id => id != 0).Distinct().ToArray();
        var known = _tables;
        if (Stopwatch.GetElapsedTime(known.ReadAt) >= TypesLifetime) known = new Tables(Stopwatch.GetTimestamp(), []);
        var asked = true;
        if (!ids.All(known.ById.ContainsKey))
        {
            // One that isn't found, a temporary table or one that this transaction has just made, stays empty.
            var found = new Dictionary<uint, Dictionary<short, ColumnOrigin>>(known.ById);
            foreach (var id in ids) found[id] = [];
            asked = await AsideAsync("""
                SELECT a.attrelid, a.attnum, n.nspname::text, c.relname::text, a.attname::text, c.relkind IN ('v', 'm')
                FROM pg_catalog.pg_attribute a JOIN pg_catalog.pg_class c ON c.oid = a.attrelid JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                WHERE a.attrelid = ANY ($1) AND c.relpersistence <> 't'
                """, [new NpgsqlParameter<uint[]> { TypedValue = ids, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Oid }],
                // The server doesn't say what is behind a view.
                r => found[r.GetFieldValue<uint>(0)][r.GetInt16(1)] = new ColumnOrigin(r.GetString(2), r.GetString(3), r.GetString(4), Exact: !r.GetBoolean(5)), ct).ConfigureAwait(false);
            known = known with { ById = found };
            // An empty one may be there for the next call.
            if (asked && ids.All(id => found[id].Count > 0)) _tables = known;
        }
        return columns.Select(c => c.Table == 0 ? [] : !asked ? null
            : known.ById[c.Table].TryGetValue(c.Column, out var origin) ? (IReadOnlyList<ColumnOrigin>)[origin] : []).ToList();
    }

    private sealed record Tables(long ReadAt, Dictionary<uint, Dictionary<short, ColumnOrigin>> ById);

    /// <summary>Asks the server something while the call's own connection is busy. When that fails, nothing is read, the answer is
    /// false, and the call goes on without it.</summary>
    private async Task<bool> AsideAsync(string sql, NpgsqlParameter[] parameters, Action<NpgsqlDataReader> read, CancellationToken ct)
    {
        try
        {
            // Not from the pool, where it could wait for the very connection that waits for it.
            await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_connectionString) { Pooling = false }.ConnectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddRange(parameters);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false)) read(reader);
            return true;
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException or IOException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    public async Task<SearchResult> SearchAsync(SearchRequest request, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(defaults.QueryTimeout));
        try
        {
            return await PostgresCatalog.SearchAsync(connection, request, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException || deadline.IsCancellationRequested)
        {
            NpgsqlConnection.ClearPool(connection);
            ct.ThrowIfCancellationRequested();
            throw new ToolException(ErrorCodes.Timeout, $"The search took longer than {defaults.QueryTimeout} s and was cancelled.");
        }
        catch (PostgresException e) when (!IsFatal(e))
        {
            throw new ToolException(ErrorCodes.Execution, Describe(e), e);
        }
        catch (NpgsqlException e)
        {
            NpgsqlConnection.ClearPool(connection);
            throw new ToolException(ErrorCodes.SourceUnavailable, $"The connection to source '{source.Id}' was lost: {Describe(e)}", e);
        }
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        for (var again = false; ; again = true)
        {
            var connection = new NpgsqlConnection(_connectionString);
            var connected = false;
            try
            {
                await connection.OpenAsync(ct).ConfigureAwait(false);
                connected = true;
                if (connection.PostgreSqlVersion.Major < 13)
                    throw new ToolException(ErrorCodes.SourceUnavailable, $"Source '{source.Id}' is PostgreSQL version {connection.PostgreSqlVersion}. MeowQuery needs 13 or later.");
                await PrepareAsync(connection, ct).ConfigureAwait(false);
                return connection;
            }
            catch (Exception e)
            {
                if (connected && e is NpgsqlException) NpgsqlConnection.ClearPool(connection);
                await connection.DisposeAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (e is ToolException) throw;
                // The pool gave a connection that had died while idle. Nothing of the call has run yet.
                if (connected && !again && e is NpgsqlException) continue;
                // Whatever it is (a certificate file, a name that doesn't resolve), it means no connection.
                throw new ToolException(ErrorCodes.SourceUnavailable, $"Cannot connect to source '{source.Id}' ({source}): {Describe(e)}", e);
            }
        }
    }

    /// <summary>The lexer relies on standard strings, <see cref="PostgresCells"/> on ISO dates and hex. The server's own time limit is
    /// for when MeowQuery is gone and can't cancel; otherwise MeowQuery's comes first.</summary>
    private async Task PrepareAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT set_config('standard_conforming_strings', 'on', false), set_config('datestyle', 'ISO', false), set_config('bytea_output', 'hex', false),
                set_config('statement_timeout', '{Math.Min((defaults.QueryTimeout + 1L) * 1000, int.MaxValue)}', false)
            """, connection);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A host with no network between it and MeowQuery, where TLS buys nothing: loopback, or a Unix-domain socket (a path, or
    /// '@' for an abstract one). An empty host is the default socket.</summary>
    private static bool IsLocal(string? host) =>
        string.IsNullOrEmpty(host) || host.StartsWith('/') || host.StartsWith('@')
        || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));

    /// <summary>The server ends the session after these.</summary>
    private static bool IsFatal(PostgresException e) => e.InvariantSeverity is "FATAL" or "PANIC";

    /// <summary>Transaction control and SET leave the catalog as it was, so there is no need to read it again after them (spike C6).</summary>
    private static bool IsCatalogStable(SqlStatement statement) =>
        statement.Tokens.Count > 0 && (statement.Tokens[0].Is("BEGIN") || statement.Tokens[0].Is("START") || statement.Tokens[0].Is("SET")
            || statement.Tokens[0].Is("SAVEPOINT") || statement.Tokens[0].Is("COMMIT") || statement.Tokens[0].Is("ROLLBACK") || statement.Tokens[0].Is("RELEASE"));

    private static string Describe(Exception e, string? sql = null)
    {
        if (e is PostgresException p)
        {
            var line = sql is not null && p.Position > 0 ? $", line {sql.Take(p.Position - 1).Count(c => c == '\n') + 1}" : "";
            return $"{p.MessageText} (error {p.SqlState}{line}){(p.Hint is null ? "" : $" Hint: {p.Hint}")}";
        }
        var cause = e.GetBaseException();
        return cause == e || e.Message.Contains(cause.Message, StringComparison.Ordinal) ? e.Message : $"{e.Message}: {cause.Message}";
    }

    internal static string ConnectionString(SourceConfig source, DefaultsConfig defaults)
    {
        var builder = new NpgsqlConnectionStringBuilder(source.ConnectionString ?? "");
        if (source.ConnectionString is null)
        {
            builder.Host = source.Host;
            if (source.Port is { } port) builder.Port = port;
            if (source.Database is not null) builder.Database = source.Database;
            builder.Username = source.User;
            if (source.Password is not null) builder.Password = source.Password;
            if (source.SearchPath is not null) builder.SearchPath = source.SearchPath;
            if (source.SslRootCert is not null) builder.RootCertificate = source.SslRootCert;
            builder.SslMode = source.SslMode switch
            {
                PostgresSslMode.Disable => SslMode.Disable,
                // As libpq does: a root certificate is there to be checked, and Npgsql would ignore it.
                PostgresSslMode.Require => source.SslRootCert is null ? SslMode.Require : SslMode.VerifyCA,
                PostgresSslMode.VerifyCa => SslMode.VerifyCA,
                PostgresSslMode.VerifyFull => SslMode.VerifyFull,
                // Prefer lets someone in the middle turn TLS off (spike D1). A remote host must encrypt; set SslMode to choose otherwise.
                _ => source.SslRootCert is not null ? SslMode.VerifyCA : IsLocal(source.Host) ? SslMode.Prefer : SslMode.Require,
            };
        }
        // Tried before TLS, it would take the place of the certificate checks above.
        if (!builder.ShouldSerialize("GSS Encryption Mode")) builder.GssEncryptionMode = GssEncryptionMode.Disable;
        if (!builder.ShouldSerialize("Timeout")) builder.Timeout = defaults.ConnectionTimeout;
        if (!builder.ShouldSerialize("Maximum Pool Size")) builder.MaxPoolSize = source.MaxPoolSize;
        if (!builder.ShouldSerialize("Application Name")) builder.ApplicationName = "MeowQuery";
        // One session for each call, reset before the next one, and in no transaction of anyone else's.
        builder.Multiplexing = false;
        builder.NoResetOnClose = false;
        builder.Enlist = false;
        return builder.ConnectionString;
    }
}
