using System.Data;
using System.Globalization;
using MeowQuery.Core;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Connectors;
using MeowQuery.Core.Masking;
using MeowQuery.Core.Results;
using MeowQuery.Core.Sql;
using MeowQuery.Core.Tools;
using Microsoft.Data.SqlClient;

namespace MeowQuery.Connectors.SqlServer;

public sealed class SqlServerConnector(SourceConfig source, DefaultsConfig defaults) : IDbConnector
{
    private const int CommandTimeoutError = -2;
    private readonly string _connectionString = ConnectionString(source, defaults);
    private readonly DomainLogin? _domainLogin = source.Authentication == SqlServerAuth.Ntlm ? new DomainLogin(source) : null;
    private readonly SqlServerMasking _masked = new();
    private volatile bool _versionChecked;

    /// <summary>Whether the driver takes the source's settings, a raw ConnectionString above all. Doesn't connect.</summary>
    public static bool Accepts(SourceConfig source, DefaultsConfig defaults)
    {
        try
        {
            using var connection = new SqlConnection(ConnectionString(source, defaults));
            return true;
        }
        catch (Exception e) when (e is ArgumentException or FormatException or OverflowException)
        {
            return false;
        }
    }

    public async Task CheckAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The rights on the database, its schemas and its tables, roles included. Not EXECUTE: a procedure may write, but a
    /// read-only tool runs none.</summary>
    public async Task<string?> WritableAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        // Schemas 16384 to 16399 are the empty ones that the fixed roles own: every member of db_datareader may write to that one.
        await using var command = new SqlCommand("""
            SELECT CASE
                WHEN EXISTS (SELECT 1 FROM (VALUES ('INSERT'), ('UPDATE'), ('DELETE'), ('ALTER')) p (name) WHERE HAS_PERMS_BY_NAME(QUOTENAME(DB_NAME()), 'DATABASE', p.name) = 1)
                    THEN 'the whole database'
                WHEN EXISTS (SELECT 1 FROM sys.schemas s CROSS JOIN (VALUES ('INSERT'), ('UPDATE'), ('DELETE'), ('ALTER')) p (name)
                    WHERE s.schema_id NOT BETWEEN 16384 AND 16399 AND HAS_PERMS_BY_NAME(QUOTENAME(s.name), 'SCHEMA', p.name) = 1) THEN 'at least one schema'
                WHEN EXISTS (SELECT 1 FROM sys.objects o CROSS JOIN (VALUES ('INSERT'), ('UPDATE'), ('DELETE'), ('ALTER')) p (name)
                    WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0
                        AND HAS_PERMS_BY_NAME(QUOTENAME(SCHEMA_NAME(o.schema_id)) + '.' + QUOTENAME(o.name), 'OBJECT', p.name) = 1) THEN 'at least one table'
            END
            """, connection) { CommandTimeout = defaults.QueryTimeout };
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    public async Task<ToolResponse> ExecuteAsync(ExecuteRequest request, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var formatter = new ResultFormatter(source.Id, request.MaxRows, request.MaxResponseChars, request.Masking);
        connection.InfoMessage += (_, e) => formatter.AddMessage(request.Strict?.Redact(e.Message) ?? e.Message);
        // One time limit for the whole call.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(defaults.QueryTimeout));
        var reads = request.Statements.Select(s => s.OnlyReads(SqlDialect.TSql)).ToList();
        // What any other call leaves in its session (an open transaction with its locks, EXECUTE AS, SET NOEXEC) must not wait in
        // the pool for the next one.
        var clean = request.ReadOnly || reads.All(r => r);
        var done = 0;
        var keep = false;
        try
        {
            if (request.Strict is { } strict && await _masked.ReadAsync(connection, null, strict, deadline.Token).ConfigureAwait(false) is { } database) strict.Use(database);
            if (request.ReadOnly) await RunReadOnlyAsync().ConfigureAwait(false);
            else await RunAsync().ConfigureAwait(false);
            keep = clean;
            return formatter.Complete();
        }
        catch (Exception e) when (e is SqlException or OperationCanceledException or InvalidOperationException && Interrupted(e, deadline.Token))
        {
            ct.ThrowIfCancellationRequested();
            throw new ToolException(ErrorCodes.Timeout, $"The query took longer than {defaults.QueryTimeout} s and was cancelled.{KeptWork()}");
        }
        catch (SqlException e)
        {
            // Severity 20 and up ends the connection.
            keep = e.Class < 20 && clean;
            throw e.Class < 20
                ? new ToolException(ErrorCodes.Execution, $"{Describe(e)}{Position()}{KeptWork()}", e)
                : new ToolException(ErrorCodes.SourceUnavailable, $"The connection to source '{source.Id}' was lost: {Describe(e)}{KeptWork()}", e);
        }
        catch (ToolException e) when (e.Code == ErrorCodes.MaskingViolation && done > 0 && !request.ReadOnly)
        {
            throw new ToolException(e.Code, e.Message.Replace(" Nothing was executed.", "", StringComparison.Ordinal) + Position() + KeptWork());
        }
        catch (ToolException e) when (e.Code == ErrorCodes.Execution)
        {
            keep = false;
            throw;
        }
        finally
        {
            if (!keep) SqlConnection.ClearPool(connection);
        }

        async Task RunAsync()
        {
            var changed = false;
            foreach (var statement in request.Statements)
            {
                // A new view, say. Asking changes @@ROWCOUNT, as below, so it waits when the statement reads that and no table.
                if (changed && request.Strict is { } strict && !(ReadsRowCount(statement) && !statement.Tokens.Any(t => t.Is("FROM"))))
                {
                    if (await _masked.ReadAsync(connection, null, strict, deadline.Token).ConfigureAwait(false) is { } database) strict.Renew(database);
                    changed = false;
                }
                changed |= !reads[done];
                // Stopping a statement that writes would undo its work. With XACT_ABORT on, stopping a SELECT would undo the
                // open transaction, and the statements after it would run outside any.
                // Asking changes @@ROWCOUNT, so a statement that may read it isn't asked about, and is read to its end.
                var mayStop = reads[done] && (clean || (!ReadsRowCount(statement) && !await InTransactionAsync().ConfigureAwait(false)));
                await RunStatementAsync(connection, null, statement, formatter, mayStop, request, deadline.Token).ConfigureAwait(false);
                done++;
            }
            if (clean) return;
            await using var close = new SqlCommand("SET NOEXEC OFF; IF @@TRANCOUNT > 0 BEGIN ROLLBACK; SELECT 1 END ELSE SELECT 0", connection);
            if (await close.ExecuteScalarAsync(deadline.Token).ConfigureAwait(false) is 1)
                formatter.AddMessage("MeowQuery: the transaction was still open at the end of the call, so it was rolled back. Put BEGIN TRAN and COMMIT in one call.");
        }

        async Task<bool> InTransactionAsync()
        {
            await using var command = new SqlCommand("SELECT @@TRANCOUNT", connection);
            return await command.ExecuteScalarAsync(deadline.Token).ConfigureAwait(false) is not 0;
        }

        async Task RunReadOnlyAsync()
        {
            // With XACT_ABORT on, stopping a long result would end the transaction and look like an escape.
            await using (var setup = new SqlCommand("SET XACT_ABORT OFF", connection)) await setup.ExecuteNonQueryAsync(deadline.Token).ConfigureAwait(false);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(deadline.Token).ConfigureAwait(false);
            var (id, _) = await TransactionAsync(connection, transaction, deadline.Token).ConfigureAwait(false);
            try
            {
                foreach (var statement in request.Statements)
                {
                    SqlException? error = null;
                    try
                    {
                        await RunStatementAsync(connection, transaction, statement, formatter, mayStop: true, request, deadline.Token).ConfigureAwait(false);
                    }
                    catch (SqlException e) when (e.Class < 20 && !Interrupted(e, deadline.Token))
                    {
                        error = e;
                    }
                    // The escape check of FR-4.1, after each statement so that nothing more runs outside the transaction.
                    var (now, count) = await TransactionAsync(connection, transaction, deadline.Token).ConfigureAwait(false);
                    if (now != id && (error is null || count > 0))
                        throw new ToolException(ErrorCodes.ReadOnlyViolation,
                            "The SQL left MeowQuery's read-only transaction, so it may have written to the database. Check the data, and please report this SQL: the read-only check should have refused it.");
                    if (error is not null)
                    {
                        // The error itself may have ended the transaction. That connection isn't used again.
                        if (now != id) throw new ToolException(ErrorCodes.Execution, Describe(error) + Position(), error);
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
                    }
                    done++;
                }
            }
            finally
            {
                try
                {
                    if (connection.State == ConnectionState.Open) await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e) when (e is SqlException or InvalidOperationException)
                {
                    // Already ended by the server, or the connection is gone: either way nothing is kept.
                    SqlConnection.ClearPool(connection);
                }
            }
        }

        string Position() => request.Statements.Count > 1 ? $" (statement {done + 1} of {request.Statements.Count})" : "";

        string KeptWork() => !request.ReadOnly && done > 0
            ? $" The {done} statement(s) before it ran, and what they wrote is kept unless it was in an open transaction."
            : "";
    }

    /// <summary>The one column of a result set that holds a plan.</summary>
    private const string PlanColumn = "Microsoft SQL Server 2005 XML Showplan";

    /// <summary>Spike S3. Estimated: under SHOWPLAN_XML nothing runs, transaction control and SET included. Actual: STATISTICS XML
    /// sends the statement's rows, then a plan per statement that ran (a trigger's too). Both inside a transaction that is rolled
    /// back, with the escape check of FR-4.1 after the setting is off again: while it is on, the check's SELECT gives a plan.</summary>
    public async Task<ExplainResult> ExplainAsync(ExplainRequest request, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var messages = new List<string>();
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(defaults.QueryTimeout));
        var setting = request.Analyze ? "STATISTICS XML" : "SHOWPLAN_XML";
        var keep = false;
        SqlTransaction? transaction = null;
        try
        {
            if (request.Strict is { } strict)
            {
                if (await _masked.ReadAsync(connection, null, strict, deadline.Token).ConfigureAwait(false) is { } database) strict.Use(database);
                strict.Check(request.Statement);
            }
            // As in read-only execute_sql: an error must not end the transaction by itself.
            await using (var setup = new SqlCommand("SET XACT_ABORT OFF", connection)) await setup.ExecuteNonQueryAsync(deadline.Token).ConfigureAwait(false);
            transaction = (SqlTransaction)await connection.BeginTransactionAsync(deadline.Token).ConfigureAwait(false);
            var (id, _) = await TransactionAsync(connection, transaction, deadline.Token).ConfigureAwait(false);
            // SET SHOWPLAN_XML must be alone in its batch.
            await using (var on = new SqlCommand($"SET {setting} ON", connection, transaction)) await on.ExecuteNonQueryAsync(deadline.Token).ConfigureAwait(false);
            var plans = new List<string>();
            SqlException? error = null;
            try
            {
                await using var command = new SqlCommand(Batch(request.Statement), connection, transaction) { CommandTimeout = 0 };
                await using var reader = await command.ExecuteReaderAsync(deadline.Token).ConfigureAwait(false);
                do
                {
                    // NextResultAsync skips the query's own rows: they are never returned.
                    if (reader.FieldCount != 1 || reader.GetName(0) != PlanColumn || reader.GetFieldType(0) != typeof(string)) continue;
                    // The SQL can name a result column like the plan's to smuggle its rows out, and an int column there gave an error
                    // (spike B1). A real plan is a ShowPlan XML document, so take the result set only when every row is one.
                    var rows = new List<string>();
                    var genuine = true;
                    while (await reader.ReadAsync(deadline.Token).ConfigureAwait(false))
                    {
                        var value = reader.GetString(0);
                        genuine &= value.StartsWith("<ShowPlanXML", StringComparison.Ordinal);
                        rows.Add(value);
                    }
                    if (genuine) plans.AddRange(rows);
                }
                while (await reader.NextResultAsync(deadline.Token).ConfigureAwait(false));
            }
            catch (SqlException e) when (e.Class < 20 && !Interrupted(e, deadline.Token))
            {
                error = e;
            }
            // Some errors end the transaction (S3: 262, a trigger's THROW), and then a command can't name it.
            var live = transaction.Connection is null ? null : transaction;
            await using (var off = new SqlCommand($"SET {setting} OFF", connection, live)) await off.ExecuteNonQueryAsync(deadline.Token).ConfigureAwait(false);
            var (now, count) = await TransactionAsync(connection, live, deadline.Token).ConfigureAwait(false);
            if (now != id && (error is null || count > 0))
                throw new ToolException(ErrorCodes.ReadOnlyViolation, request.Analyze
                    ? "The SQL left MeowQuery's transaction, so what it wrote may have been kept. Check the data, and please report this SQL: explain_sql should have refused it."
                    : "The SQL left MeowQuery's read-only transaction, so it may have written to the database. Check the data, and please report this SQL: explain_sql should have refused it.");
            if (error is not null) throw new ToolException(ErrorCodes.Execution, Describe(error) + Advice(error, request), error);
            keep = true;
            return new ExplainResult("xml", plans, messages);
        }
        catch (Exception e) when (e is SqlException or OperationCanceledException or InvalidOperationException && Interrupted(e, deadline.Token))
        {
            ct.ThrowIfCancellationRequested();
            throw new ToolException(ErrorCodes.Timeout, $"The plan took longer than {defaults.QueryTimeout} s and was cancelled.");
        }
        catch (SqlException e)
        {
            throw e.Class < 20
                ? new ToolException(ErrorCodes.Execution, Describe(e), e)
                : new ToolException(ErrorCodes.SourceUnavailable, $"The connection to source '{source.Id}' was lost: {Describe(e)}", e);
        }
        finally
        {
            try
            {
                if (transaction?.Connection is not null && connection.State == ConnectionState.Open) await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e) when (e is SqlException or InvalidOperationException)
            {
                keep = false;
            }
            // The pool's reset turns SHOWPLAN off (S3), but after a failure nothing of the session is trusted.
            if (!keep) SqlConnection.ClearPool(connection);
        }
    }

    /// <summary>What to do about a missing permission, which S3 found two of.</summary>
    private static string Advice(SqlException e, ExplainRequest request) => e.Number switch
    {
        262 => " The login needs the SHOWPLAN permission for plans: GRANT SHOWPLAN TO <user> in this database.",
        229 when !request.Analyze && request.Statement.Tokens.Any(t => t.Is("INSERT") || t.Is("UPDATE") || t.Is("DELETE") || t.Is("MERGE")) =>
            " A plan of a write needs the right to make that write, even though nothing runs.",
        _ => "",
    };

    private static async Task RunStatementAsync(SqlConnection connection, SqlTransaction? transaction, SqlStatement statement, ResultFormatter formatter, bool mayStop, ExecuteRequest request, CancellationToken ct)
    {
        var strict = request.Strict?.Check(statement);
        var described = request.Masking is not null ? await OriginsAsync(connection, transaction, statement, ct).ConfigureAwait(false) : null;
        await using var command = new SqlCommand(Batch(statement), connection, transaction) { CommandTimeout = 0 };
        var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var stopped = false;
        try
        {
            var hasRows = false;
            do
            {
                if (reader.FieldCount == 0) continue;
                // The description is of the first result set only.
                var origins = !hasRows && described is not null && Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).SequenceEqual(described.Select(d => d.Name))
                    ? described.Select(d => d.Origins).ToList()
                    : null;
                hasRows = true;
                if (!await formatter.AddRowsAsync(statement.Text, reader, ct, SqlServerCells.For(reader), origins, strict).ConfigureAwait(false)) continue;
                // Rows are left. NextResultAsync reads past them.
                if (!mayStop) continue;
                stopped = true;
                // Reading stops here to not pull a big result set to its end; a statement that returns more than one (EXEC of a
                // procedure) would lose the later ones with no sign, so say so (spike C3).
                if (statement.Tokens.Any(t => t.Is("EXEC") || t.Is("EXECUTE")))
                    formatter.AddMessage("MeowQuery: reading stopped at the row limit, so any further result sets of this statement were not read. Narrow the query or raise MaxRows to see them.");
                break;
            }
            while (await reader.NextResultAsync(ct).ConfigureAwait(false));
            if (!hasRows) formatter.AddAffected(statement.Text, reader.RecordsAffected >= 0 ? reader.RecordsAffected : null);
            // A write that also returns rows (INSERT … OUTPUT) added no count entry, but the audit still needs what it changed (spike D7).
            else if (!stopped && reader.RecordsAffected >= 0) formatter.RecordAffected(reader.RecordsAffected);
        }
        finally
        {
            if (stopped) command.Cancel();
            try
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }
            catch (SqlException) when (stopped)
            {
                // "Operation cancelled by user", as asked.
            }
        }
    }

    /// <summary>Asks the server which table and column each result column shows (spike S4), without touching the user's SQL. It sees
    /// through aliases, CTEs and subqueries. For a view it is asked twice: mode 1 names the table behind it, mode 2 the view.
    /// Null when the server can't say, as for SQL that uses a temporary table made in it.</summary>
    private static async Task<List<(string Name, IReadOnlyList<ColumnOrigin> Origins)>?> OriginsAsync(SqlConnection connection, SqlTransaction? transaction, SqlStatement statement, CancellationToken ct)
    {
        // Nothing to describe, and asking would change the @@ROWCOUNT that SELECT @@ROWCOUNT is about to read.
        if (!statement.Tokens.Any(t => t.Is("FROM") || t.Is("OUTPUT") || t.Is("EXEC") || t.Is("EXECUTE"))) return null;
        await using var command = new SqlCommand("""
            SELECT m.mode, d.name, d.source_schema, d.source_table, d.source_column
            FROM (VALUES (1), (2)) m (mode) CROSS APPLY sys.dm_exec_describe_first_result_set(@sql, NULL, m.mode) d
            WHERE d.is_hidden = 0 ORDER BY m.mode, d.column_ordinal
            """, connection, transaction) { CommandTimeout = 0 };
        command.Parameters.Add("@sql", SqlDbType.NVarChar, -1).Value = Batch(statement);
        var modes = new List<(string Name, ColumnOrigin? Origin)>[] { [], [] };
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            // The user's own SET SHOWPLAN or NOEXEC gives something else.
            if (reader.FieldCount != 5) return null;
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var table = reader.IsDBNull(3) ? null : reader.GetString(3);
                modes[reader.GetInt32(0) - 1].Add((reader.IsDBNull(1) ? "" : reader.GetString(1), table is null || reader.IsDBNull(4)
                    ? null
                    : new ColumnOrigin(reader.IsDBNull(2) ? "" : reader.GetString(2), table, reader.GetString(4), Exact: table[0] != '#')));
            }
        }
        catch (SqlException e) when (e.Class < 20 && !Interrupted(e, ct))
        {
            return null;
        }
        if (modes[0].Count == 0 || modes[0].Count != modes[1].Count) return null;
        return modes[0].Zip(modes[1], (table, view) => (table.Name, (IReadOnlyList<ColumnOrigin>)new[] { table.Origin, view.Origin }.OfType<ColumnOrigin>().Distinct().ToList())).ToList();
    }

    private static bool ReadsRowCount(SqlStatement statement) =>
        statement.Text.Contains("@@ROWCOUNT", StringComparison.OrdinalIgnoreCase) || statement.Text.Contains("ROWCOUNT_BIG", StringComparison.OrdinalIgnoreCase);

    /// <summary>A statement as the server gets it. The split takes its ';' away, and MERGE must end in one (error 10713).</summary>
    private static string Batch(SqlStatement statement) => statement.Text + ";";

    private static async Task<(long Id, int Count)> TransactionAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken ct)
    {
        await using var command = new SqlCommand("SELECT CURRENT_TRANSACTION_ID(), @@TRANCOUNT", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt32(1));
    }

    public async Task<SearchResult> SearchAsync(SearchRequest request, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(defaults.QueryTimeout));
        try
        {
            return await SqlServerCatalog.SearchAsync(connection, request, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SqlException or OperationCanceledException or InvalidOperationException && Interrupted(e, deadline.Token))
        {
            SqlConnection.ClearPool(connection);
            ct.ThrowIfCancellationRequested();
            throw new ToolException(ErrorCodes.Timeout, $"The search took longer than {defaults.QueryTimeout} s and was cancelled.");
        }
        catch (SqlException e)
        {
            if (e.Class >= 20) SqlConnection.ClearPool(connection);
            throw new ToolException(e.Class >= 20 ? ErrorCodes.SourceUnavailable : ErrorCodes.Execution, Describe(e), e);
        }
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqlConnection(_connectionString);
        try
        {
            await (_domainLogin?.OpenAsync(connection, ct) ?? connection.OpenAsync(ct)).ConfigureAwait(false);
            if (!_versionChecked) await CheckVersionAsync(connection, ct).ConfigureAwait(false);
            return connection;
        }
        catch (Exception e)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            // InvalidOperationException: every connection of the pool is in use.
            if (e is SqlException or InvalidOperationException)
                throw new ToolException(ErrorCodes.SourceUnavailable, $"Cannot connect to source '{source.Id}' ({source}): {(e is SqlException s ? Describe(s) : e.Message)}{LoginHint(e)}", e);
            throw;
        }
    }

    /// <summary>SQL Server 2016 or later (A-5). Azure SQL calls itself version 12.</summary>
    private async Task CheckVersionAsync(SqlConnection connection, CancellationToken ct)
    {
        await using var command = new SqlCommand("SELECT CAST(SERVERPROPERTY('EngineEdition') AS int)", connection);
        var edition = (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        var major = int.Parse(connection.ServerVersion.Split('.')[0], CultureInfo.InvariantCulture);
        if (major < 13 && edition is not (5 or 6 or 8 or 9 or 11 or 12))
            throw new ToolException(ErrorCodes.SourceUnavailable, $"Source '{source.Id}' is SQL Server version {connection.ServerVersion}. MeowQuery needs 2016 (13.0) or later.");
        _versionChecked = true;
    }

    private static bool Interrupted(Exception e, CancellationToken deadline) => deadline.IsCancellationRequested || e is SqlException { Number: CommandTimeoutError };

    private string LoginHint(Exception e) =>
        _domainLogin is not null && DomainLogin.IsRefused(e) ? " Check Domain, User and Password."
        : source.Authentication == SqlServerAuth.EntraDefault && e.Message.Contains("Active Directory", StringComparison.Ordinal) ? " To sign in on this computer, run: az login"
        : "";

    private static string Describe(SqlException e)
    {
        var first = e.Errors.Count > 0 ? e.Errors[0] : null;
        return first is null || first.Number == 0 ? e.Message : $"{first.Message} (error {first.Number}, line {first.LineNumber})";
    }

    internal static string ConnectionString(SourceConfig source, DefaultsConfig defaults)
    {
        var builder = new SqlConnectionStringBuilder(source.ConnectionString ?? "");
        if (source.ConnectionString is null)
        {
            // A port says all that an instance name would be looked up for.
            builder.DataSource = source.Port is { } port ? $"{source.Host},{port}" : source.InstanceName is { } instance ? $@"{source.Host}\{instance}" : source.Host;
            if (source.Database is not null) builder.InitialCatalog = source.Database;
            switch (source.Authentication)
            {
                case SqlServerAuth.Integrated or SqlServerAuth.Ntlm:
                    builder.IntegratedSecurity = true;
                    break;
                case SqlServerAuth.EntraDefault:
                    builder.Authentication = SqlAuthenticationMethod.ActiveDirectoryDefault;
                    break;
                case SqlServerAuth.EntraServicePrincipal:
                    builder.Authentication = SqlAuthenticationMethod.ActiveDirectoryServicePrincipal;
                    break;
                case SqlServerAuth.EntraManagedIdentity:
                    builder.Authentication = SqlAuthenticationMethod.ActiveDirectoryManagedIdentity;
                    break;
            }
            if (!builder.IntegratedSecurity)
            {
                if (source.User is not null) builder.UserID = source.User;
                if (source.Password is not null) builder.Password = source.Password;
            }
            if (source.Authentication == SqlServerAuth.Ntlm)
            {
                // SqlClient keeps a pool for each connection string and Windows user, and DomainLogin's tokens all count as the
                // user of this process: without a string of its own a source gets connections logged in as another's account (S5).
                builder.ApplicationName = $"MeowQuery ({source.Id})";
                // A reconnect inside a command would not be impersonated.
                builder.ConnectRetryCount = 0;
            }
            if (source.Encrypt is { } encrypt) builder.Encrypt = encrypt ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional;
            if (source.TrustServerCertificate is { } trust) builder.TrustServerCertificate = trust;
            if (source.ReadOnlyIntent) builder.ApplicationIntent = ApplicationIntent.ReadOnly;
        }
        if (!builder.ShouldSerialize("Connect Timeout")) builder.ConnectTimeout = defaults.ConnectionTimeout;
        if (!builder.ShouldSerialize("Max Pool Size")) builder.MaxPoolSize = source.MaxPoolSize;
        if (!builder.ShouldSerialize("Application Name")) builder.ApplicationName = "MeowQuery";
        // Otherwise the pool repeats a failed connection's error for a while instead of trying again (FR-1.4).
        if (!builder.ShouldSerialize("Pool Blocking Period")) builder.PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock;
        // One command at a time, and no enlisting in a transaction of anyone else's.
        builder.MultipleActiveResultSets = false;
        builder.Enlist = false;
        return builder.ConnectionString;
    }
}
