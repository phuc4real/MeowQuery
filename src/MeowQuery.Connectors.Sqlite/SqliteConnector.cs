using System.Diagnostics;
using MeowQuery.Core;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Connectors;
using MeowQuery.Core.Masking;
using MeowQuery.Core.Results;
using MeowQuery.Core.Sql;
using MeowQuery.Core.Tools;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace MeowQuery.Connectors.Sqlite;

/// <summary>A connection for each call, not pooled: opening a file costs little, and an idle connection would keep the file locked on
/// Windows. The driver does everything on the calling thread, so a call runs on one of its own.</summary>
/// <param name="mayCreate">A tool of the source may write, so a file that isn't there is made by the first execute_sql (FR-1.4).</param>
/// <param name="seed">SQL that fills a <c>:memory:</c> database when it is first used.</param>
public sealed class SqliteConnector(SourceConfig source, DefaultsConfig defaults, bool mayCreate, string? seed = null) : IDbConnector, IDisposable
{
    private const string Memory = ":memory:";

    /// <summary>Virtual machine steps between two looks at the token.</summary>
    private const int StepsPerCheck = 1_000;

    /// <summary>The most characters a LIKE or GLOB pattern may have. Longer than any real pattern, short enough that one match can't run
    /// for long (spike C8). SQLite's own default is 50,000.</summary>
    private const int LikePatternLimit = 4_096;

    private readonly string _file = source.FilePath ?? Memory;

    /// <summary>Writes go one at a time (§8), and so does everything on the one connection of a <c>:memory:</c> database.</summary>
    private readonly SemaphoreSlim _alone = new(1, 1);

    private SqliteConnection? _memory;

    private bool InMemory => _file == Memory;

    /// <summary>Whether the driver takes a raw ConnectionString. Doesn't open the file.</summary>
    public static bool Accepts(SourceConfig source)
    {
        try
        {
            var builder = new SqliteConnectionStringBuilder(source.ConnectionString ?? "");
            // The bundled SQLite has no encryption.
            return builder.Password.Length == 0 && builder.Mode != SqliteOpenMode.Memory;
        }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidCastException or OverflowException)
        {
            return false;
        }
    }

    /// <summary>Whether the source's file is there. Always true for <c>:memory:</c>.</summary>
    public static bool FileExists(SourceConfig source) => source.FilePath is null or Memory || File.Exists(source.FilePath);

    public void Dispose()
    {
        _memory?.Dispose();
        _alone.Dispose();
    }

    public Task CheckAsync(CancellationToken ct)
    {
        // It must not make the file.
        if (mayCreate && !FileExists(source) && Directory.Exists(Path.GetDirectoryName(_file))) return Task.CompletedTask;
        return RunAsync(SqliteOpenMode.ReadOnly, "check", (_, _) => Task.FromResult(true), ct);
    }

    public Task<ToolResponse> ExecuteAsync(ExecuteRequest request, CancellationToken ct)
    {
        var done = 0;
        return RunAsync(request.ReadOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate, "query", async (connection, token) =>
        {
            var formatter = new ResultFormatter(source.Id, request.MaxRows, request.MaxResponseChars, request.Masking);
            request.Strict?.Use(request.Strict.Read(SqliteCatalog.ForMasking(connection)));
            // Reading the whole catalog before every statement of a writable call is slow (spike C2). Only a DDL or an ATTACH/DETACH can
            // change what masking must know, and both move the schema stamp, so re-read only when it has.
            var stamp = request.Strict is not null && !request.ReadOnly ? SchemaStamp(connection) : null;
            foreach (var statement in request.Statements)
            {
                // The statement before may have made a view, say.
                if (done > 0 && !request.ReadOnly && request.Strict is not null && SchemaStamp(connection) is var now && now != stamp)
                {
                    request.Strict.Renew(request.Strict.Read(SqliteCatalog.ForMasking(connection)));
                    stamp = now;
                }
                try
                {
                    await RunStatementAsync(connection, statement, formatter, request, token).ConfigureAwait(false);
                }
                catch (ToolException e) when (e.Code == ErrorCodes.MaskingViolation && done > 0 && !request.ReadOnly)
                {
                    throw new ToolException(e.Code, e.Message.Replace(" Nothing was executed.", "", StringComparison.Ordinal) + Where());
                }
                done++;
            }
            if (InTransaction(connection))
            {
                Run(connection, "ROLLBACK");
                formatter.AddMessage("MeowQuery: the transaction was still open at the end of the call, so it was rolled back. Put BEGIN and COMMIT in one call.");
            }
            return formatter.Complete();
        }, ct, Where);

        string Where() => (request.Statements.Count > 1 ? $" (statement {done + 1} of {request.Statements.Count})" : "")
            + (!request.ReadOnly && done > 0 ? $" The {done} statement(s) before it ran, and what they wrote is kept unless it was in an open transaction." : "");
    }

    /// <summary>Estimated: EXPLAIN QUERY PLAN on a read-only connection, which runs nothing and takes a write too. Actual: the same,
    /// then the statement itself, timed, in a transaction that is rolled back.</summary>
    public Task<ExplainResult> ExplainAsync(ExplainRequest request, CancellationToken ct) =>
        RunAsync(request.Analyze ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly, "plan", (connection, token) =>
        {
            if (request.Strict is { } strict)
            {
                strict.Use(strict.Read(SqliteCatalog.ForMasking(connection)));
                strict.Check(request.Statement);
            }
            if (request.Analyze) Run(connection, "BEGIN");
            var plan = Plan(connection, request.Statement.Text, token);
            if (!request.Analyze) return Task.FromResult(new ExplainResult("text", [plan], []));
            var watch = Stopwatch.StartNew();
            long rows = 0;
            using (var command = Command(connection, request.Statement.Text))
            using (var reader = Start(command, token))
            {
                while (reader.Read()) rows++;
                if (reader.FieldCount == 0) rows = reader.RecordsAffected;
            }
            var elapsed = watch.Elapsed.TotalMilliseconds;
            // A trigger may have ended it, with RAISE(ROLLBACK), but then the statement has failed.
            if (InTransaction(connection)) Run(connection, "ROLLBACK");
            return Task.FromResult(new ExplainResult("text", [plan], [], elapsed, rows));
        }, ct);

    public Task<SearchResult> SearchAsync(SearchRequest request, CancellationToken ct) =>
        RunAsync(SqliteOpenMode.ReadOnly, "search", (connection, _) => Task.FromResult(SqliteCatalog.Search(connection, request)), ct);

    /// <param name="where">Ends the message of an error or a timeout: which statement, what is kept.</param>
    private async Task<T> RunAsync<T>(SqliteOpenMode mode, string what, Func<SqliteConnection, CancellationToken, Task<T>> work, CancellationToken ct, Func<string>? where = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(defaults.QueryTimeout));
        var token = deadline.Token;
        var alone = InMemory || mode != SqliteOpenMode.ReadOnly;
        var entered = false;
        try
        {
            if (alone)
            {
                await _alone.WaitAsync(token).ConfigureAwait(false);
                entered = true;
            }
            return await Task.Run(async () =>
            {
                var connection = Open(mode, token);
                try
                {
                    return await work(connection, token).ConfigureAwait(false);
                }
                finally
                {
                    Release(connection);
                }
            }, token).ConfigureAwait(false);
        }
        catch (Exception e) when (token.IsCancellationRequested && e is OperationCanceledException or SqliteException { SqliteErrorCode: raw.SQLITE_INTERRUPT })
        {
            ct.ThrowIfCancellationRequested();
            throw new ToolException(ErrorCodes.Timeout, $"The {what} took longer than {defaults.QueryTimeout} s and was cancelled. Another program may be holding a lock on the database.{where?.Invoke()}");
        }
        catch (SqliteException e)
        {
            throw new ToolException(ErrorCodes.Execution, Describe(e) + where?.Invoke(), e);
        }
        finally
        {
            if (entered) _alone.Release();
        }
    }

    private SqliteConnection Open(SqliteOpenMode mode, CancellationToken token)
    {
        if (!InMemory && mode != SqliteOpenMode.ReadWriteCreate && !File.Exists(_file))
            throw Unavailable(mayCreate ? "the file does not exist yet. The first execute_sql makes it" : "the file does not exist");
        var connection = InMemory && _memory is not null ? _memory : new SqliteConnection(ConnectionString(mode));
        try
        {
            if (connection != _memory)
            {
                connection.Open();
                if (InMemory)
                {
                    if (seed is not null) Run(connection, seed);
                    _memory = connection;
                }
            }
            // The driver has no way to stop a statement, and sqlite3_interrupt misses one that is about to start.
            raw.sqlite3_progress_handler(connection.Handle!, StepsPerCheck, _ => token.IsCancellationRequested ? 1 : 0, null!);
            // A LIKE or GLOB runs inside one VM step, so the progress handler can't cut it off: a long pattern makes it run past the
            // timeout (spike C8). This caps the pattern, not the data, so real queries aren't touched.
            raw.sqlite3_limit(connection.Handle!, raw.SQLITE_LIMIT_LIKE_PATTERN_LENGTH, LikePatternLimit);
            // The file is read only now.
            WhenFree(connection, () => Run(connection, "SELECT count(*) FROM sqlite_schema"), token);
            if (mode == SqliteOpenMode.ReadOnly)
            {
                Run(connection, "PRAGMA query_only = ON");
                // VACUUM INTO writes a file even on a read-only connection. It attaches that file first (spike S6).
                raw.sqlite3_limit(connection.Handle!, raw.SQLITE_LIMIT_ATTACHED, 0);
            }
            return connection;
        }
        catch (Exception e)
        {
            if (connection == _memory) Release(connection);
            else connection.Dispose();
            if (e is SqliteException s && s.SqliteErrorCode != raw.SQLITE_INTERRUPT) throw Unavailable(Describe(s) + Hint(s), e);
            throw;
        }
    }

    /// <summary>What to do about a file that is fine but can't be opened (FR-1.4). SQLite's own text leads nowhere.</summary>
    private string Hint(SqliteException e) => e.SqliteErrorCode switch
    {
        raw.SQLITE_READONLY when e.SqliteExtendedErrorCode == raw.SQLITE_READONLY_ROLLBACK =>
            ". A write was cut off and left a journal next to the file, and a read-only connection can't undo it. Nothing committed is lost. Any statement of an execute_sql that is not read-only undoes it, and so does another program that opens the file for writing.",
        raw.SQLITE_CANTOPEN when File.Exists(_file) =>
            ". The file is there. If it is in WAL mode, SQLite needs the files -wal and -shm next to it, even to read, and may not be allowed to make or open them.",
        _ => "",
    };

    private ToolException Unavailable(string reason, Exception? cause = null) =>
        new(ErrorCodes.SourceUnavailable, $"Cannot open source '{source.Id}' ({source}): {reason}", cause);

    /// <summary>A file's connection is closed. The one of a <c>:memory:</c> database holds the data, so it is made ready for the next call.</summary>
    private void Release(SqliteConnection connection)
    {
        if (connection != _memory)
        {
            connection.Dispose();
            return;
        }
        raw.sqlite3_progress_handler(connection.Handle!, 0, null!, null!);
        raw.sqlite3_limit(connection.Handle!, raw.SQLITE_LIMIT_ATTACHED, 10);
        if (InTransaction(connection)) Run(connection, "ROLLBACK");
        Run(connection, "PRAGMA query_only = OFF");
    }

    private static async Task RunStatementAsync(SqliteConnection connection, SqlStatement statement, ResultFormatter formatter, ExecuteRequest request, CancellationToken ct)
    {
        var strict = request.Strict?.Check(statement);
        var views = request.Masking is not null ? SqliteCatalog.Views(connection) : null;
        using var command = Command(connection, statement.Text);
        using var reader = Start(command, ct);
        if (reader.FieldCount == 0)
        {
            // For anything else the driver repeats the count of an earlier statement.
            var changes = statement.Tokens[0] is var first && (first.Is("INSERT") || first.Is("UPDATE") || first.Is("DELETE") || first.Is("REPLACE") || first.Is("WITH"));
            formatter.AddAffected(statement.Text, changes ? reader.RecordsAffected : null);
            return;
        }
        var more = await formatter.AddRowsAsync(statement.Text, reader, ct, origins: views is null ? null : Origins(reader, statement, views), strict: strict).ConfigureAwait(false);
        // INSERT … RETURNING: leaving it half-way could undo it.
        if (more && !statement.OnlyReads(SqlDialect.Sqlite))
            while (await reader.ReadAsync(ct).ConfigureAwait(false)) { }
    }

    /// <summary>Which table and column each result column shows. SQLite looks through views and doesn't say which, so when the SQL
    /// names one, a rule written for the view has to match by the column's name.</summary>
    private static List<IReadOnlyList<ColumnOrigin>?> Origins(SqliteDataReader reader, SqlStatement statement, HashSet<string> views)
    {
        var exact = !statement.Tokens.Any(t => views.Contains(t.Kind == SqlTokenKind.String ? t.Text.Trim('\'') : t.Text));
        var handle = reader.Handle!;
        return Enumerable.Range(0, reader.FieldCount).Select(i =>
            raw.sqlite3_column_table_name(handle, i).utf8_to_string() is { Length: > 0 } table
                ? (IReadOnlyList<ColumnOrigin>)[new ColumnOrigin(raw.sqlite3_column_database_name(handle, i).utf8_to_string(), table, raw.sqlite3_column_origin_name(handle, i).utf8_to_string(), exact)]
                : []).ToList<IReadOnlyList<ColumnOrigin>?>();
    }

    /// <summary>The plan as a tree, as the sqlite3 shell shows it.</summary>
    private static string Plan(SqliteConnection connection, string sql, CancellationToken ct)
    {
        using var command = Command(connection, "EXPLAIN QUERY PLAN " + sql);
        using var reader = Start(command, ct);
        var depths = new Dictionary<long, int> { [0] = 0 };
        var lines = new List<string>();
        while (reader.Read())
        {
            var depth = depths.GetValueOrDefault(reader.GetInt64(1));
            depths[reader.GetInt64(0)] = depth + 1;
            lines.Add(new string(' ', depth * 2) + reader.GetString(3));
        }
        return string.Join('\n', lines);
    }

    /// <summary>Starts a statement, which is when a lock is met.</summary>
    private static SqliteDataReader Start(SqliteCommand command, CancellationToken ct)
    {
        SqliteDataReader? reader = null;
        try
        {
            WhenFree(command.Connection!, () => reader = command.ExecuteReader(), ct);
        }
        catch (InvalidOperationException e)
        {
            throw new ToolException(ErrorCodes.Execution, "The SQL has a parameter without a value. Write the value in its place.", e);
        }
        return reader!;
    }

    /// <summary>While another program has the database locked, tries again until the call's time is over. The driver itself waits by
    /// sleeping, deaf to a cancellation, so it gets one second at a time. Inside a transaction waiting may never end: each side can
    /// be waiting for the other, so there the lock is an error.</summary>
    private static void WhenFree(SqliteConnection connection, Action action, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                action();
                return;
            }
            catch (SqliteException e) when (e.SqliteErrorCode is raw.SQLITE_BUSY or raw.SQLITE_LOCKED && !InTransaction(connection))
            {
                // Once more.
            }
        }
    }

    private static bool InTransaction(SqliteConnection connection) => raw.sqlite3_get_autocommit(connection.Handle!) == 0;

    /// <summary>The attached databases and each one's schema version: it changes on a DDL, and the list changes on ATTACH or DETACH, so
    /// an unchanged stamp means the catalog masking reads is still current (spike C2). Cheap next to reading the catalog.</summary>
    private static string SchemaStamp(SqliteConnection connection)
    {
        var schemas = new List<string>();
        using (var command = Command(connection, "SELECT name FROM pragma_database_list"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) schemas.Add(reader.GetString(0));
        var stamp = new System.Text.StringBuilder();
        foreach (var schema in schemas)
        {
            using var command = Command(connection, $"PRAGMA \"{schema.Replace("\"", "\"\"", StringComparison.Ordinal)}\".schema_version");
            stamp.Append(schema).Append(':').Append(command.ExecuteScalar()).Append(';');
        }
        return stamp.ToString();
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql) => new(sql, connection);

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = Command(connection, sql);
        command.ExecuteNonQuery();
    }

    /// <summary>The driver writes: SQLite Error 1: 'no such table: x'.</summary>
    private static string Describe(SqliteException e)
    {
        var start = e.Message.IndexOf(": '", StringComparison.Ordinal);
        var text = start < 0 ? e.Message : e.Message[(start + 3)..].TrimEnd('.').TrimEnd('\'');
        return $"{text} (error {e.SqliteErrorCode})";
    }

    private string ConnectionString(SqliteOpenMode mode) => new SqliteConnectionStringBuilder(source.ConnectionString ?? "")
    {
        DataSource = _file, Mode = InMemory ? SqliteOpenMode.Memory : mode, Cache = SqliteCacheMode.Private, Pooling = false, DefaultTimeout = 1,
    }.ConnectionString;
}
