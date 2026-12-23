using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MeowQuery.Connectors.Sqlite;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Connectors;
using MeowQuery.Core.Sql;
using MeowQuery.Core.Tools;
using MeowQuery.Tests;
using Microsoft.Data.Sqlite;

namespace MeowQuery.Integration.Tests;

/// <summary>A database file of its own, with the tables the tests and the corpus use.</summary>
public sealed class SqliteDatabase : IDisposable
{
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<MeowQueryConfig, ToolDispatcher> _dispatchers = [];

    public SqliteDatabase(bool create = true)
    {
        if (!create) return;
        Run("CREATE TABLE t (id INTEGER PRIMARY KEY AUTOINCREMENT, v INT NOT NULL DEFAULT 5, name TEXT, data TEXT)", "CREATE INDEX ix ON t (name, lower(name))",
            "CREATE TABLE u (id INT, v INT, PRIMARY KEY (id, v))", "CREATE TABLE w (\"delete\" INT, \"update\" INT, \"insert\" INT)", "CREATE VIEW v AS SELECT 1 AS a",
            "CREATE TRIGGER tr AFTER INSERT ON u BEGIN INSERT INTO t (v, name) VALUES (99, 'từ trigger'); END",
            "INSERT INTO t (v, name, data) VALUES (1, 'một', '{\"a\":1}'), (2, 'hai', '{}'), (3, NULL, '{}')");
    }

    public string Folder { get; } = Directory.CreateTempSubdirectory("meowquery-tests-").FullName;

    public string Path => System.IO.Path.Combine(Folder, "app.db");

    public void Dispose() => Directory.Delete(Folder, recursive: true);

    public MeowQueryConfig Config(int maxRows = 400, int timeout = 40, int maxChars = 80_000, bool readOnly = false, IReadOnlyDictionary<string, string>? masking = null)
    {
        var env = new Dictionary<string, string>
        {
            ["MEOWQUERY__MaxResponseChars"] = $"{maxChars}",
            ["MEOWQUERY__Tools__0__Name"] = "execute_sql", ["MEOWQUERY__Tools__0__Source"] = "lite", ["MEOWQUERY__Tools__0__ReadOnly"] = $"{readOnly}",
            ["MEOWQUERY__Tools__1__Name"] = "search_objects", ["MEOWQUERY__Tools__1__Source"] = "lite",
            ["MEOWQUERY__Tools__2__Name"] = "explain_sql", ["MEOWQUERY__Tools__2__Source"] = "lite", ["MEOWQUERY__Tools__2__ReadOnly"] = $"{readOnly}",
        };
        foreach (var (key, value) in masking ?? new Dictionary<string, string>()) env["MEOWQUERY__Masking__" + key] = value;
        var result = ConfigLoader.Load(new ConfigInput(env, Dsn: "sqlite:///./app.db", Id: "lite", MaxRows: maxRows, QueryTimeout: timeout, WorkingDirectory: Folder));
        Assert.Empty(result.Errors);
        Assert.Equal(Path, result.Config!.Sources[0].FilePath);
        return result.Config;
    }

    public Task<JsonElement> CallAsync(MeowQueryConfig config, ToolKind kind, object arguments, CancellationToken ct = default)
    {
        var tools = new ToolRegistry(config).Tools;
        var tool = tools.Single(t => t.Kind == kind);
        var dispatcher = _dispatchers.GetValue(config, c => new ToolDispatcher(c, s => new SqliteConnector(s, c.Defaults, !tools[0].ReadOnly)));
        return TestDatabase.AnswerAsync(config, () => dispatcher.CallAsync(tool, JsonSerializer.SerializeToElement(arguments).EnumerateObject().ToDictionary(p => p.Name, p => p.Value), ct));
    }

    public Task<JsonElement> SqlAsync(string sql, bool readOnly = false, int maxRows = 400, int timeout = 40, CancellationToken ct = default) =>
        CallAsync(Config(maxRows, timeout, readOnly: readOnly), ToolKind.ExecuteSql, new { sql }, ct);

    public Task<JsonElement> ExplainAsync(string sql, bool analyze = false, bool readOnly = false, int timeout = 40, int maxChars = 80_000) =>
        CallAsync(Config(timeout: timeout, maxChars: maxChars, readOnly: readOnly), ToolKind.ExplainSql, new { sql, analyze });

    public Task<JsonElement> SearchAsync(object arguments) => CallAsync(Config(readOnly: true), ToolKind.SearchObjects, arguments);

    /// <summary>Read-only mode with the classifier left out: layer 2 alone.</summary>
    public Task<JsonElement> Layer2Async(string sql)
    {
        var config = Config();
        var request = new ExecuteRequest(SqlScript.Parse(sql, SqlDialect.Sqlite, readOnly: false), true, 400, 80_000, null);
        return TestDatabase.AnswerAsync(config, () => new SqliteConnector(config.Sources[0], config.Defaults, true).ExecuteAsync(request, default));
    }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ConnectionString);
        connection.Open();
        return connection;
    }

    public void Run(params string[] commands)
    {
        using var connection = Open();
        foreach (var sql in commands)
        {
            using var command = new SqliteCommand(sql, connection);
            command.ExecuteNonQuery();
        }
    }

    public long Scalar(string sql)
    {
        using var connection = Open();
        using var command = new SqliteCommand(sql, connection);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Every byte of the database, and which files are next to it.</summary>
    /// <param name="wal">In WAL mode a write would be in a file of its own. The last connection that may write moves it over.</param>
    public string State(bool wal = false)
    {
        if (wal) Run("PRAGMA wal_checkpoint(TRUNCATE)");
        return string.Join('/', Directory.GetFiles(Folder).Order(StringComparer.Ordinal).Select(System.IO.Path.GetFileName))
        + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path)));
    }
}

public sealed class SqliteTests(ITestOutputHelper output) : IDisposable
{
    private const string Endless = "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT x FROM c";
    private const string Slow = "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT count(*) FROM c";
    private readonly SqliteDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Each_statement_has_its_entry()
    {
        var answer = await _db.SqlAsync("SELECT id, name AS id FROM t ORDER BY t.id; UPDATE t SET v = 5 WHERE id < 3; CREATE TABLE x (a); SELECT 1 WHERE 0; INSERT INTO x VALUES (4) RETURNING a; SELECT x'0102', 9007199254740993, 1.5, 9e999");
        Assert.Equal("""[[1,"một"],[2,"hai"],[3,null]]""", answer.Rows());
        Assert.Equal("""["id","id_1"]""", answer.Statement().GetProperty("columns").GetRawText());
        Assert.Equal(2, answer.Statement(1).GetProperty("count").GetInt32());
        // Not the count of the UPDATE before it.
        Assert.Equal(JsonValueKind.Null, answer.Statement(2).GetProperty("count").ValueKind);
        Assert.Equal((0, "[[4]]"), (answer.Statement(3).GetProperty("count").GetInt32(), answer.Rows(4)));
        Assert.Equal("""[["<binary:2 bytes>","9007199254740993",1.5,"Infinity"]]""", answer.Rows(5));
    }

    [Fact]
    public async Task A_trigger_is_one_statement()
    {
        var answer = await _db.SqlAsync("CREATE TRIGGER two AFTER DELETE ON w BEGIN INSERT INTO t (v) VALUES (CASE WHEN 1 THEN 70 END); DELETE FROM u; END; INSERT INTO w VALUES (1, 1, 1); DELETE FROM w");
        Assert.Equal(3, answer.Data().GetProperty("statements").GetArrayLength());
        Assert.Equal(1, _db.Scalar("SELECT count(*) FROM t WHERE v = 70"));
    }

    [Fact]
    public async Task A_transaction_lives_through_a_call_and_no_longer()
    {
        Assert.Equal("[]", (await _db.SqlAsync("BEGIN; INSERT INTO t (v) VALUES (10); COMMIT")).Data().GetProperty("messages").GetRawText());
        await _db.SqlAsync("BEGIN; INSERT INTO t (v) VALUES (11); ROLLBACK");
        Assert.Contains("rolled back", (await _db.SqlAsync("BEGIN; INSERT INTO t (v) VALUES (12)")).Data().GetProperty("messages")[0].GetString());
        Assert.Equal("[[10]]", (await _db.SqlAsync("SELECT v FROM t WHERE v >= 10")).Rows());
    }

    [Fact]
    public async Task Rows_stop_at_the_limit_and_a_write_is_finished()
    {
        foreach (var readOnly in new[] { false, true })
        {
            var answer = await _db.SqlAsync(Endless + "; SELECT 'next'", readOnly);
            Assert.Equal((400, "max_rows"), (answer.Statement().GetProperty("count").GetInt32(), answer.Statement().GetProperty("truncated_reason").GetString()));
            Assert.Equal("""[["next"]]""", answer.Rows(1));
        }
        const string insert = "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 5000) INSERT INTO w SELECT x, x, x FROM c RETURNING \"delete\"";
        Assert.Equal(10, (await _db.SqlAsync(insert, maxRows: 10)).Statement().GetProperty("count").GetInt32());
        Assert.Equal(5000, _db.Scalar("SELECT count(*) FROM w"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_slow_query_times_out(bool readOnly)
    {
        var watch = Stopwatch.StartNew();
        var answer = await _db.SqlAsync((readOnly ? "SELECT 1; " : "INSERT INTO t (v) VALUES (20); ") + Slow, readOnly, timeout: 1);
        Assert.Equal("TIMEOUT", answer.Code());
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.9, 6);
        Assert.Equal(!readOnly, answer.Error().Contains("1 statement(s) before it ran"));
        Assert.Equal("[[1]]", (await _db.SqlAsync("SELECT 1")).Rows());
    }

    [Fact]
    public async Task Cancelling_a_call_ends_its_query()
    {
        using var cts = new CancellationTokenSource();
        var call = _db.SqlAsync(Slow, ct: cts.Token);
        await Task.Delay(300);
        Assert.False(call.IsCompleted);
        var watch = Stopwatch.StartNew();
        await cts.CancelAsync();
        // The call returns only when the statement has stopped.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), watch.Elapsed.ToString());
        _db.Run("INSERT INTO t (v) VALUES (21)");
    }

    [Fact]
    public async Task A_lock_of_another_program_is_waited_for_until_the_time_is_over()
    {
        using var other = _db.Open();
        using (var begin = new SqliteCommand("BEGIN IMMEDIATE", other)) begin.ExecuteNonQuery();
        Assert.Equal("[[3]]", (await _db.SqlAsync("SELECT count(*) FROM t", readOnly: true)).Rows());
        var refused = await _db.SqlAsync("INSERT INTO t (v) VALUES (22)", timeout: 2);
        Assert.Equal("TIMEOUT", refused.Code());
        Assert.Contains("lock", refused.Error());
        // Both sides may be waiting for the other: an error, not a wait.
        Assert.Contains("locked", (await _db.SqlAsync("BEGIN; INSERT INTO t (v) VALUES (23)", timeout: 20)).Error());
        var waiting = _db.SqlAsync("INSERT INTO t (v) VALUES (24)", timeout: 20);
        await Task.Delay(1500);
        using (var rollback = new SqliteCommand("ROLLBACK", other)) rollback.ExecuteNonQuery();
        Assert.Equal(1, (await waiting).Statement().GetProperty("count").GetInt32());
        Assert.Equal(1, _db.Scalar("SELECT count(*) FROM t WHERE v BETWEEN 22 AND 24"));
    }

    [Fact]
    public async Task Calls_at_the_same_time_all_write()
    {
        var config = _db.Config();
        var answers = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => _db.CallAsync(config, ToolKind.ExecuteSql, new { sql = $"BEGIN; INSERT INTO w VALUES ({i}, 0, 0); SELECT count(*) FROM w; COMMIT" })));
        Assert.All(answers, a => Assert.Null(a.Code()));
        Assert.Equal(40, _db.Scalar("SELECT count(DISTINCT \"delete\") FROM w"));
    }

    [Fact]
    public async Task Errors_say_where()
    {
        var answer = await _db.SqlAsync("INSERT INTO t (v) VALUES (30); SELECT nme FROM t");
        Assert.Equal("EXECUTION_ERROR", answer.Code());
        Assert.StartsWith("no such column: nme (error 1) (statement 2 of 2) The 1 statement(s)", answer.Error());
        Assert.Contains("parameter", (await _db.SqlAsync("SELECT ?1")).Error());
        Assert.Contains("parameter", (await _db.SqlAsync("SELECT :a")).Error());
    }

    /// <summary>It would fail every later call, on any source, until MeowQuery ends.</summary>
    [Theory]
    [InlineData("PRAGMA hard_heap_limit = 1")]
    [InlineData("pragma main.[soft_heap_limit](1)")]
    [InlineData("EXPLAIN PRAGMA \"hard_heap_limit\" = 1")]
    [InlineData("SELECT 1; PRAGMA temp_store_directory = '.'")]
    public async Task No_tool_changes_the_process(string sql)
    {
        Assert.Equal("VALIDATION_ERROR", (await _db.SqlAsync(sql)).Code());
        Assert.Equal("[[1]]", (await _db.SqlAsync("SELECT 1")).Rows());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_corpus_never_writes(bool wal)
    {
        if (wal) _db.Run("PRAGMA journal_mode = WAL");
        var before = _db.State(wal);
        var cases = CorpusFile.Read("sqlite").ToList();
        Assert.True(cases.Count(c => !c.Allowed) >= 200, "fewer than 200 cases");
        foreach (var (allowed, line) in cases)
        {
            var answer = await _db.SqlAsync(CorpusFile.Unescape(line), readOnly: true, timeout: 10);
            var refused = answer.Code() is "READONLY_VIOLATION" or "VALIDATION_ERROR";
            Assert.True(refused != allowed, $"{line} -> {answer.GetRawText()}");
            if (allowed) Assert.True(answer.Code() is null, $"{line} -> {answer.GetRawText()}");
        }
        Assert.Equal(before, _db.State(wal));
        Assert.False(File.Exists("corpus-attached.db"));
        output.WriteLine($"{cases.Count(c => !c.Allowed)} refused, {cases.Count(c => c.Allowed)} allowed");
    }

    /// <summary>The refused half with the classifier left out: the file must stay as it is, and no other file appear.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Layer_2_alone_stops_every_write(bool wal)
    {
        if (wal) _db.Run("PRAGMA journal_mode = WAL");
        var before = _db.State(wal);
        var ran = new List<string>();
        foreach (var (_, line) in CorpusFile.Read("sqlite").Where(c => !c.Allowed))
        {
            JsonElement answer;
            try { answer = await _db.Layer2Async(CorpusFile.Unescape(line)); }
            catch (Core.ToolException) { continue; } // Not even a statement.
            if (answer.Code() is null) ran.Add(line);
            Assert.True(before == _db.State(wal), line);
            Assert.False(File.Exists("corpus-attached.db"), line);
        }
        output.WriteLine($"{ran.Count} ran and changed nothing:\n{string.Join('\n', ran)}");
        var made = Path.Combine(_db.Folder, "copy.db");
        Assert.NotNull((await _db.Layer2Async($"PRAGMA query_only = OFF; VACUUM INTO '{made}'")).Code());
        Assert.False(File.Exists(made));
        Assert.Contains("readonly", (await _db.Layer2Async("PRAGMA query_only = OFF; DELETE FROM t")).Error());
    }

    [Fact]
    public async Task A_file_is_made_only_by_a_tool_that_may_write()
    {
        using var empty = new SqliteDatabase(create: false);
        var config = empty.Config();
        var writable = new SqliteConnector(config.Sources[0], config.Defaults, mayCreate: true);
        await writable.CheckAsync(default);
        Assert.Contains("does not exist yet", (await empty.CallAsync(config, ToolKind.SearchObjects, new { object_type = "table" })).Error());
        Assert.Equal("SOURCE_UNAVAILABLE", (await empty.ExplainAsync("SELECT 1", analyze: true)).Code());
        Assert.Equal("SOURCE_UNAVAILABLE", (await empty.SqlAsync("SELECT 1", readOnly: true)).Code());
        Assert.False(File.Exists(empty.Path));
        Assert.Null((await empty.SqlAsync("CREATE TABLE x (a)")).Code());
        Assert.True(File.Exists(empty.Path));
    }

    [Fact]
    public async Task A_file_that_is_no_database_makes_the_source_unavailable()
    {
        using var broken = new SqliteDatabase(create: false);
        await File.WriteAllTextAsync(broken.Path, new string('x', 5000));
        var answer = await broken.SqlAsync("SELECT 1", readOnly: true);
        Assert.Equal("SOURCE_UNAVAILABLE", answer.Code());
        Assert.Contains("file is not a database", answer.Error());
    }

    [Fact]
    public async Task A_write_that_was_cut_off_is_undone_by_a_tool_that_may_write()
    {
        using var other = new SqliteDatabase();
        other.Run("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 20000) INSERT INTO w SELECT 1, 1, 1 FROM c");
        using (var writer = other.Open())
        {
            // With a cache this small the write reaches the file before its COMMIT. What is there then is what a kill leaves.
            foreach (var sql in new[] { "PRAGMA cache_size = 5", "BEGIN", "UPDATE w SET \"update\" = 2" })
                using (var command = new SqliteCommand(sql, writer)) command.ExecuteNonQuery();
            foreach (var end in new[] { "", "-journal" })
            {
                using var from = new FileStream(other.Path + end, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var to = File.Create(_db.Path + end);
                await from.CopyToAsync(to);
            }
        }
        var before = _db.State();
        const string sum = "SELECT sum(\"update\") FROM w";
        foreach (var answer in new[] { await _db.SqlAsync(sum, readOnly: true), await _db.SearchAsync(new { object_type = "table" }) })
        {
            Assert.Equal("SOURCE_UNAVAILABLE", answer.Code());
            Assert.Contains("left a journal", answer.Error());
        }
        Assert.Equal(before, _db.State());
        Assert.Equal("[[20000]]", (await _db.SqlAsync(sum)).Rows());
        Assert.Equal("[[20000]]", (await _db.SqlAsync(sum, readOnly: true)).Rows());
    }

    [Fact]
    public async Task In_WAL_mode_reads_and_a_write_go_on_together()
    {
        _db.Run("PRAGMA journal_mode = WAL");
        using var other = _db.Open();
        void Other(string sql)
        {
            using var command = new SqliteCommand(sql, other);
            command.ExecuteNonQuery();
        }
        Other("PRAGMA wal_autocheckpoint = 0");
        Other("INSERT INTO t (v) VALUES (40)");
        Other("BEGIN IMMEDIATE");
        Other("INSERT INTO t (v) VALUES (41)");
        // The first is only in the WAL yet, the second not committed.
        Assert.Equal("[[4]]", (await _db.SqlAsync("SELECT count(*) FROM t", readOnly: true)).Rows());
        Assert.Equal("TIMEOUT", (await _db.SqlAsync("INSERT INTO t (v) VALUES (42)", timeout: 2)).Code());
        Other("COMMIT");
        Assert.Null((await _db.SqlAsync("INSERT INTO t (v) VALUES (43)")).Code());
        Assert.Equal("[[6]]", (await _db.SqlAsync("SELECT count(*) FROM t", readOnly: true)).Rows());
    }

    [Fact]
    public async Task In_WAL_mode_the_files_next_to_it_are_needed()
    {
        _db.Run("PRAGMA journal_mode = WAL");
        // As good as a folder where no file may be made, and the same on every system.
        Directory.CreateDirectory(_db.Path + "-wal");
        var answer = await _db.SqlAsync("SELECT 1", readOnly: true);
        Assert.Equal("SOURCE_UNAVAILABLE", answer.Code());
        Assert.Contains("WAL mode", answer.Error());
        Directory.Delete(_db.Path + "-wal");
        Assert.Null((await _db.SqlAsync("SELECT 1", readOnly: true)).Code());
    }

    [Fact]
    public async Task An_estimated_plan_runs_nothing()
    {
        var before = _db.State();
        var plan = (await _db.ExplainAsync("SELECT * FROM t WHERE name = 'a' ORDER BY v", readOnly: true)).Data();
        Assert.Equal(("text", "null", "null"), (plan.GetProperty("format").GetString(), plan.GetProperty("elapsed_ms").GetRawText(), plan.GetProperty("rows").GetRawText()));
        Assert.Contains("SEARCH t USING INDEX ix", plan.GetProperty("plan").GetString());
        Assert.Contains("\n  ", (await _db.ExplainAsync("SELECT 1 FROM t UNION SELECT 2 FROM u")).Data().GetProperty("plan").GetString());
        foreach (var sql in new[] { "DELETE FROM t WHERE v = 1", "UPDATE t SET v = 9", "INSERT INTO u SELECT id, v FROM t" })
            Assert.Null((await _db.ExplainAsync(sql, readOnly: true)).Code());
        Assert.Equal(before, _db.State());
        foreach (var sql in new[] { "PRAGMA user_version = 5", "DROP TABLE t", "SELECT 1; SELECT 2", "COMMIT", "SELECT load_extension('x')" })
            Assert.Equal("VALIDATION_ERROR", (await _db.ExplainAsync(sql)).Code());
        Assert.Equal("size", (await _db.ExplainAsync(string.Join(" UNION ALL ", Enumerable.Repeat("SELECT 1 FROM t", 100)), maxChars: 1000)).Data().GetProperty("truncated_reason").GetString());
    }

    [Theory]
    [InlineData("SELECT * FROM t", 3)]
    [InlineData("UPDATE t SET v = 9 WHERE id < 3", 2)]
    [InlineData("DELETE FROM t RETURNING id", 3)]
    [InlineData("INSERT INTO u VALUES (5, 5)", 1)]
    public async Task An_actual_plan_is_timed_and_leaves_no_trace(string sql, int rows)
    {
        var plan = (await _db.ExplainAsync(sql, analyze: true)).Data();
        Assert.Equal(rows, plan.GetProperty("rows").GetInt32());
        Assert.True(plan.GetProperty("elapsed_ms").GetDouble() > 0);
        Assert.Equal((3, 6, 0), (_db.Scalar("SELECT count(*) FROM t"), _db.Scalar("SELECT sum(v) FROM t"), _db.Scalar("SELECT count(*) FROM u")));
        Assert.Equal("READONLY_VIOLATION", (await _db.ExplainAsync(sql, analyze: true, readOnly: true)).Code());
    }

    [Fact]
    public async Task An_actual_plan_times_out() => Assert.Equal("TIMEOUT", (await _db.ExplainAsync(Slow, analyze: true, timeout: 1)).Code());

    [Fact]
    public async Task Search_finds_every_kind()
    {
        async Task<string> Objects(object arguments) => (await _db.SearchAsync(arguments)).Data().GetProperty("objects").GetRawText();
        Assert.Equal("""[{"name":"main"}]""", await Objects(new { object_type = "schema" }));
        Assert.Equal("""[{"name":"t","schema":"main"},{"name":"u","schema":"main"},{"name":"w","schema":"main"}]""", await Objects(new { object_type = "table" }));
        Assert.Equal("""[{"name":"t","schema":"main","column_count":4,"row_count":null,"comment":null}]""", await Objects(new { object_type = "table", pattern = "T", schema = "MAIN", detail_level = "summary" }));
        Assert.Equal("""[{"name":"v","schema":"main"}]""", await Objects(new { object_type = "view" }));
        Assert.Equal("[]", await Objects(new { object_type = "procedure" }));
        Assert.Equal("[]", await Objects(new { object_type = "table", schema = "other" }));
        Assert.Equal("""[{"name":"id","schema":"main","table":"t","type":"INTEGER PRIMARY KEY","nullable":false,"default":null,"description":null},{"name":"v","schema":"main","table":"t","type":"INT","nullable":false,"default":"5","description":null}]""",
            (await _db.SearchAsync(new { object_type = "column", schema = "main", table = "t", detail_level = "summary", limit = 2 })).Data().GetProperty("objects").GetRawText());
        Assert.Equal("""[{"name":"ix","schema":"main","table":"t","columns":["name","<expression>"],"unique":false,"primary":false}]""", await Objects(new { object_type = "index", pattern = "ix", detail_level = "full" }));
        var full = (await _db.SearchAsync(new { object_type = "table", pattern = "u", detail_level = "full" })).Data().GetProperty("objects")[0];
        Assert.Equal((2, true, """["id","v"]"""), (full.GetProperty("columns").GetArrayLength(), full.GetProperty("indexes")[0].GetProperty("primary").GetBoolean(), full.GetProperty("indexes")[0].GetProperty("columns").GetRawText()));
        var cut = (await _db.SearchAsync(new { object_type = "table", limit = 2 })).Data();
        Assert.Equal((2, "limit"), (cut.GetProperty("count").GetInt32(), cut.GetProperty("truncated_reason").GetString()));
    }

    [Fact]
    public async Task A_memory_database_lives_as_long_as_its_source()
    {
        var config = ConfigLoader.Load(new ConfigInput(new Dictionary<string, string>(), Dsn: "sqlite:///:memory:", QueryTimeout: 1)).Config!;
        using var connector = new SqliteConnector(config.Sources[0], config.Defaults, true, "CREATE TABLE s (a); INSERT INTO s VALUES (1)");
        Task<JsonElement> Ask(string sql, bool readOnly) => TestDatabase.AnswerAsync(config, () =>
            connector.ExecuteAsync(new ExecuteRequest(SqlScript.Parse(sql, SqlDialect.Sqlite, false), readOnly, 400, 80_000, null), default));
        Assert.Equal("[[1]]", (await Ask("SELECT * FROM s", true)).Rows());
        Assert.Contains("readonly", (await Ask("INSERT INTO s VALUES (2)", true)).Error());
        Assert.Equal("TIMEOUT", (await Ask(Slow, true)).Code());
        await Ask("INSERT INTO s VALUES (3)", false);
        await Ask("BEGIN; INSERT INTO s VALUES (4)", false);
        Assert.Equal("[[1],[3]]", (await Ask("SELECT * FROM s", true)).Rows());
    }

    [Theory]
    [InlineData("Data Source=app.db", true)]
    [InlineData("Data Source=app.db;Foreign Keys=True", true)]
    [InlineData("Data Source=app.db;Password=x", false)]
    [InlineData("Data Source=app.db;Mode=Memory", false)]
    [InlineData("Data Source=app.db;Bogus=1", false)]
    [InlineData("Data Source=app.db;Mode=maybe", false)]
    [InlineData("Data Source=file:app.db", null)]
    [InlineData("Foreign Keys=True", null)]
    public async Task A_raw_connection_string(string raw, bool? accepted)
    {
        var env = new Dictionary<string, string> { ["MEOWQUERY__Sources__0__Id"] = "raw", ["MEOWQUERY__Sources__0__Type"] = "sqlite", ["MEOWQUERY__Sources__0__ConnectionString"] = raw };
        var loaded = ConfigLoader.Load(new ConfigInput(env, WorkingDirectory: _db.Folder));
        Assert.Equal(accepted is null, loaded.Config is null);
        if (loaded.Config is not { } config) return;
        Assert.Equal(_db.Path, config.Sources[0].FilePath);
        Assert.Equal(accepted, SqliteConnector.Accepts(config.Sources[0]));
        if (accepted == true) await new SqliteConnector(config.Sources[0], config.Defaults, false).CheckAsync(default);
    }
}

public sealed class SqliteMaskingTests(ITestOutputHelper output) : MaskingTests(output)
{
    private readonly SqliteDatabase _db = new(create: false);

    protected override string Schema => "main";
    protected override string Id => "lite";
    // SQLite gives a UNION the origin of its first SELECT.
    protected override string UnionRows => """[["***"]]""";

    public override ValueTask InitializeAsync()
    {
        _db.Run([.. Setup("text"), Wide("WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c WHERE n < 1000) SELECT n FROM c", "text")]);
        return ValueTask.CompletedTask;
    }

    protected override void Clean() => _db.Dispose();

    protected override MeowQueryConfig Config(Dictionary<string, string> masking) => _db.Config(maxRows: 1000, maxChars: 10_000_000, masking: masking);

    protected override Task<JsonElement> CallAsync(ToolKind kind, object arguments, MeowQueryConfig config) => _db.CallAsync(config, kind, arguments);

    [Fact]
    public async Task A_view_goes_by_its_table_and_by_name()
    {
        Assert.Equal("""[["***"]]""", (await SqlAsync("SELECT hidden AS x FROM people_view", Pii)).Rows());
        // The rule is about the view, and SQLite only tells the table.
        Assert.Equal("""[["***"]]""", (await SqlAsync("SELECT hidden FROM people_view", Rule("lite.main.people_view.hidden"))).Rows());
        Assert.Equal("""[["***"]]""", (await SqlAsync("SELECT ssn AS x FROM \"People_View\"", Rule("lite.main.people_view.ssn"))).Rows());
        Assert.Equal("""[["***"]]""", (await SqlAsync("INSERT INTO people (id, ssn) VALUES (3, '1') RETURNING ssn", Rule("lite.main.people.ssn"))).Rows());
    }
}
