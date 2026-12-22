using System.Data;
using System.Globalization;
using MeowQuery.Core;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Connectors;
using MeowQuery.Core.Results;
using MeowQuery.Core.Sql;
using MeowQuery.Core.Tools;
using Microsoft.Data.SqlClient;

namespace MeowQuery.Connectors.SqlServer;

public sealed class SqlServerConnector(SourceConfig source, DefaultsConfig defaults) : IDbConnector
{
    private const int CommandTimeoutError = -2;
    private readonly string _connectionString = ConnectionString(source, defaults);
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

    public async Task<ToolResponse> ExecuteAsync(ExecuteRequest request, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var formatter = new ResultFormatter(source.Id, request.MaxRows, request.MaxResponseChars);
        connection.InfoMessage += (_, e) => formatter.AddMessage(e.Message);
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
            foreach (var statement in request.Statements)
            {
                // Stopping a statement that writes would undo its work. With XACT_ABORT on, stopping a SELECT would undo the
                // open transaction, and the statements after it would run outside any.
                var mayStop = reads[done] && (clean || !await InTransactionAsync().ConfigureAwait(false));
                await RunStatementAsync(connection, null, statement, formatter, mayStop, deadline.Token).ConfigureAwait(false);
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
                        await RunStatementAsync(connection, transaction, statement, formatter, mayStop: true, deadline.Token).ConfigureAwait(false);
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

    private static async Task RunStatementAsync(SqlConnection connection, SqlTransaction? transaction, SqlStatement statement, ResultFormatter formatter, bool mayStop, CancellationToken ct)
    {
        await using var command = new SqlCommand(statement.Text, connection, transaction) { CommandTimeout = 0 };
        var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var stopped = false;
        try
        {
            var hasRows = false;
            do
            {
                if (reader.FieldCount == 0) continue;
                hasRows = true;
                if (!await formatter.AddRowsAsync(statement.Text, reader, ct, SqlServerCells.For(reader)).ConfigureAwait(false)) continue;
                // Rows are left. NextResultAsync reads past them.
                if (!mayStop) continue;
                stopped = true;
                break;
            }
            while (await reader.NextResultAsync(ct).ConfigureAwait(false));
            if (!hasRows) formatter.AddAffected(statement.Text, reader.RecordsAffected >= 0 ? reader.RecordsAffected : null);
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

    private static async Task<(long Id, int Count)> TransactionAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken ct)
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
            await connection.OpenAsync(ct).ConfigureAwait(false);
            if (!_versionChecked) await CheckVersionAsync(connection, ct).ConfigureAwait(false);
            return connection;
        }
        catch (Exception e)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            // InvalidOperationException: every connection of the pool is in use.
            if (e is SqlException or InvalidOperationException)
                throw new ToolException(ErrorCodes.SourceUnavailable, $"Cannot connect to source '{source.Id}' ({source}): {(e is SqlException s ? Describe(s) : e.Message)}", e);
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
            builder.UserID = source.User;
            builder.Password = source.Password;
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
