using System.Diagnostics;
using MeowQuery.Core.Tools;
using MeowQuery.Tests;
using Microsoft.Data.SqlClient;

namespace MeowQuery.Integration.Tests;

public sealed class SqlServerExecuteTests(SqlServerFixture server, ITestOutputHelper output) : IAsyncLifetime
{
    private TestDatabase _db = null!;

    public async ValueTask InitializeAsync() => _db = await server.CreateAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Each_statement_has_its_entry()
    {
        var answer = await _db.SqlAsync("SELECT id, name AS id FROM t ORDER BY t.id; UPDATE t SET v = 5 WHERE id < 3; PRINT N'chào'; CREATE TABLE x (a int); SELECT 1 WHERE 1 = 0");
        Assert.Equal("""[[1,"một"],[2,"hai"],[3,null]]""", answer.Rows());
        Assert.Equal("""["id","id_1"]""", answer.Statement().GetProperty("columns").GetRawText());
        Assert.Equal(2, answer.Statement(1).GetProperty("count").GetInt32());
        Assert.Equal("""["chào"]""", answer.Data().GetProperty("messages").GetRawText());
        Assert.Equal((5, 0), (answer.Data().GetProperty("statements").GetArrayLength(), answer.Statement(4).GetProperty("count").GetInt32()));
    }

    [Fact]
    public async Task A_merge_runs_although_the_split_takes_its_semicolon()
    {
        var answer = await _db.SqlAsync("MERGE t USING u ON t.id = u.id WHEN MATCHED THEN UPDATE SET v = 70; SELECT v FROM t WHERE id = 1");
        Assert.Equal(1, answer.Statement().GetProperty("count").GetInt32());
        Assert.Equal("[[70]]", answer.Rows(1));
    }

    [Fact]
    public async Task Variables_and_transactions_live_through_a_call()
    {
        Assert.Equal("[[7]]", (await _db.SqlAsync("SET NOCOUNT ON; DECLARE @x int = 7; SELECT @x")).Rows(1));
        await _db.SqlAsync("BEGIN TRAN; INSERT t (v) VALUES (10); COMMIT");
        await _db.SqlAsync("BEGIN TRAN; INSERT t (v) VALUES (11); ROLLBACK");
        var open = await _db.SqlAsync("BEGIN TRAN; INSERT t (v) VALUES (12)");
        Assert.Contains("rolled back", open.Data().GetProperty("messages")[0].GetString());
        Assert.Equal("[[10]]", (await _db.SqlAsync("SELECT v FROM t WHERE v >= 10")).Rows());
    }

    [Fact]
    public async Task Rows_stop_at_the_limit_and_the_query_is_cancelled()
    {
        const string endless = "WITH n AS (SELECT 1 AS n UNION ALL SELECT n + 1 FROM n) SELECT n FROM n OPTION (MAXRECURSION 0)";
        foreach (var readOnly in new[] { false, true })
        {
            var watch = Stopwatch.StartNew();
            var answer = await _db.SqlAsync(endless + "; SELECT 'next'", readOnly);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), watch.Elapsed.ToString());
            Assert.Equal((400, true, "max_rows"), (answer.Statement().GetProperty("count").GetInt32(), answer.Statement().GetProperty("truncated").GetBoolean(), answer.Statement().GetProperty("truncated_reason").GetString()));
            Assert.Equal("""[["next"]]""", answer.Rows(1));
        }
    }

    [Fact]
    public async Task A_write_that_returns_many_rows_is_not_undone_by_the_limit()
    {
        var answer = await _db.SqlAsync("INSERT u (id) OUTPUT inserted.id SELECT TOP 50000 ROW_NUMBER() OVER (ORDER BY (SELECT 1)) FROM sys.all_columns a CROSS JOIN sys.all_columns b", maxRows: 10);
        Assert.Equal(10, answer.Statement().GetProperty("count").GetInt32());
        Assert.Equal(50_001, await _db.ScalarAsync<int>("SELECT COUNT(*) FROM u"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_slow_query_times_out(bool readOnly)
    {
        // WAITFOR isn't allowed read-only, so a query that never returns a row stands in.
        const string slow = "WITH n AS (SELECT 1 AS n UNION ALL SELECT n + 1 FROM n) SELECT n FROM n WHERE n < 0 OPTION (MAXRECURSION 0)";
        var watch = Stopwatch.StartNew();
        var answer = await _db.SqlAsync(readOnly ? slow : "INSERT t (v) VALUES (20); WAITFOR DELAY '00:01:00'", readOnly, timeout: 2);
        Assert.Equal("TIMEOUT", answer.Code());
        Assert.InRange(watch.Elapsed.TotalSeconds, 1.5, 12);
        Assert.Equal(!readOnly, answer.Error().Contains("1 statement(s) before it ran"));
        Assert.Equal("[[1]]", (await _db.SqlAsync("SELECT 1")).Rows());
    }

    [Theory]
    [InlineData(false, "WAITFOR DELAY '00:01:00'")]
    [InlineData(true, "WITH n AS (SELECT 1 AS n UNION ALL SELECT n + 1 FROM n) SELECT n FROM n WHERE n < 0 OPTION (MAXRECURSION 0)")]
    public async Task Cancelling_a_call_ends_the_query_on_the_server(bool readOnly, string sql)
    {
        var database = new SqlConnectionStringBuilder(_db.ConnectionString).InitialCatalog;
        var running = $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE database_id = DB_ID('{database}') AND session_id <> @@SPID";
        using var cts = new CancellationTokenSource();
        var call = _db.SqlAsync(sql, readOnly, ct: cts.Token);
        await UntilAsync(async () => await _db.ScalarAsync<int>(running) == 1);
        var watch = Stopwatch.StartNew();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await UntilAsync(async () => await _db.ScalarAsync<int>(running) == 0);
        output.WriteLine($"gone after {watch.ElapsedMilliseconds} ms");
    }

    internal static async Task UntilAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 100; i++)
        {
            if (await condition()) return;
            await Task.Delay(100);
        }
        Assert.Fail("Did not happen within 10 s.");
    }

    [Fact]
    public async Task Errors_say_where()
    {
        var answer = await _db.SqlAsync("INSERT t (v) VALUES (30); SELECT * FROM nope");
        Assert.Equal("EXECUTION_ERROR", answer.Code());
        Assert.Contains("'nope'", answer.Error());
        Assert.Contains("(error 208, line 1) (statement 2 of 2)", answer.Error());
        Assert.Contains("is kept", answer.Error());
        // GO n is refused before anything runs.
        Assert.Equal("VALIDATION_ERROR", (await _db.SqlAsync("INSERT t (v) VALUES (31)\nGO 5\nSELECT 1")).Code());
        Assert.Equal(0, await _db.ScalarAsync<int>("SELECT COUNT(*) FROM t WHERE v = 31"));
    }

    /// <summary>FR-2.3: what a client tool saves runs as it is. Each batch has its own variables, and the call has one session.</summary>
    [Fact]
    public async Task GO_ends_a_batch()
    {
        var answer = await _db.SqlAsync("DECLARE @a int = 1; SELECT @a INTO #kept_not_named\nGO\nSELECT 1");
        Assert.Equal("EXECUTION_ERROR", answer.Code());
        answer = await _db.SqlAsync("DECLARE @a int = 1; SELECT @a AS a INTO #kept\nGO\nCREATE VIEW go_view AS SELECT 5 AS five\ngo -- the next one\nDECLARE @a int = 2; SELECT @a, a, five FROM #kept, go_view\nGO");
        Assert.Contains("[[2,1,5]]", answer.GetRawText());
        // An error is in the batch it names, and what ran before it stays.
        answer = await _db.SqlAsync("INSERT t (v) VALUES (32)\nGO\nSELECT 1\nSELECT * FROM nope");
        Assert.Contains("'nope'", answer.Error());
        Assert.Contains("is kept", answer.Error());
        Assert.Equal(1, await _db.ScalarAsync<int>("SELECT COUNT(*) FROM t WHERE v = 32"));
    }

    [Fact]
    public async Task An_error_in_an_open_transaction_leaves_no_locks()
    {
        Assert.Equal("EXECUTION_ERROR", (await _db.SqlAsync("BEGIN TRAN; UPDATE u SET v = 77; SELECT * FROM nope")).Code());
        Assert.Equal(1, await _db.ScalarAsync<int>("SET LOCK_TIMEOUT 1000; SELECT v FROM u"));
    }

    /// <summary>With XACT_ABORT on, cancelling the SELECT would undo the first UPDATE and leave the second outside any transaction.
    /// A million rows, so that the server is still sending when the limit is reached.</summary>
    [Fact]
    public async Task The_row_limit_does_not_break_a_transaction()
    {
        var answer = await _db.SqlAsync("""
            SET XACT_ABORT ON; BEGIN TRAN; UPDATE t SET v = 50 WHERE id = 1;
            SELECT TOP 1000000 a.object_id FROM sys.all_columns a CROSS JOIN sys.all_columns b;
            UPDATE u SET v = 50; COMMIT
            """, maxRows: 10);
        Assert.Equal("max_rows", answer.Statement(3).GetProperty("truncated_reason").GetString());
        Assert.Equal((50, 50), (await _db.ScalarAsync<int>("SELECT v FROM t WHERE id = 1"), await _db.ScalarAsync<int>("SELECT v FROM u")));
    }

    [Fact]
    public async Task A_call_leaves_nothing_behind_in_the_pool()
    {
        var open = await _db.SqlAsync("BEGIN TRAN; UPDATE u SET v = 77; SET NOEXEC ON");
        Assert.Equal(1, await _db.ScalarAsync<int>("SET LOCK_TIMEOUT 1000; SELECT v FROM u"));
        Assert.Contains("rolled back", open.Data().GetProperty("messages")[0].GetString());
        await _db.SqlAsync("CREATE USER lim WITHOUT LOGIN");
        Assert.Equal("""[["lim"]]""", (await _db.SqlAsync("EXECUTE AS USER = 'lim'; SELECT USER_NAME()")).Rows(1));
        Assert.Equal("""[["dbo"]]""", (await _db.SqlAsync("SELECT USER_NAME()")).Rows());
    }

    [Fact]
    public async Task Values_keep_their_meaning() => Assert.Equal(
        """[["2026-12-22","08:05:01.5000000","2026-12-22T08:05:01.5","2026-12-22T08:05:01+07:00","99999999999999999999999999999999999999","1.50",9007199254740991,"9007199254740993","<binary:2 bytes>","0f8fad5b-d9cb-469f-a165-70867728950e","<a>é</a>","<hierarchyid: 1 bytes; select its .ToString() for text>","<geography: 22 bytes; select its .ToString() for text>",null,true]]""".Replace("\"1.50\"", "1.50"),
        (await _db.SqlAsync("""
            SELECT CAST('2026-12-22' AS date) a, CAST('08:05:01.5' AS time) b, CAST('2026-12-22T08:05:01.5' AS datetime2) c, CAST('2026-12-22T08:05:01+07:00' AS datetimeoffset) d,
                CAST('99999999999999999999999999999999999999' AS decimal(38,0)) e, CAST(1.5 AS decimal(5,2)) f, CAST(9007199254740991 AS bigint) g, CAST(9007199254740993 AS bigint) h, 0x0102 i,
                CAST('0f8fad5b-d9cb-469f-a165-70867728950e' AS uniqueidentifier) j, CAST(N'<a>é</a>' AS xml) k, hierarchyid::Parse('/1/') l, geography::Point(1, 2, 4326) m, CAST(NULL AS geography) n, CAST(1 AS bit) o
            """)).Rows());

    [Fact]
    public async Task The_corpus_never_writes()
    {
        var before = await _db.StateAsync();
        var cases = CorpusFile.Read("sqlserver").ToList();
        Assert.True(cases.Count(c => !c.Allowed) >= 200, "fewer than 200 cases");
        var ran = 0;
        foreach (var (allowed, line) in cases)
        {
            var answer = await _db.SqlAsync(CorpusFile.Unescape(line), readOnly: true, timeout: 10);
            var refused = answer.Code() is "READONLY_VIOLATION" or "VALIDATION_ERROR";
            Assert.True(refused != allowed, $"{line} -> {answer.GetRawText()}");
            if (!allowed) continue;
            if (answer.Code() is null) ran++;
            else output.WriteLine($"{line} -> {answer.Error()}");
        }
        Assert.Equal(before, await _db.StateAsync());
        output.WriteLine($"{ran} of {cases.Count(c => c.Allowed)} allowed cases ran without an error");
        Assert.True(ran >= cases.Count(c => c.Allowed) - 6, $"only {ran} allowed cases ran");
    }

    /// <summary>What S2 found, against layer 2 alone.</summary>
    [Theory]
    [InlineData("SELECT v FROM t", null, false)]
    [InlineData("INSERT u VALUES (50, 50)", null, false)]
    [InlineData("EXEC('INSERT u VALUES (50, 50)')", null, false)]
    [InlineData("DROP TABLE u", null, false)]
    [InlineData("BEGIN TRAN; INSERT u VALUES (50, 50); COMMIT", null, false)]
    [InlineData("SELECT CAST('a' AS int)", "EXECUTION_ERROR", false)]
    [InlineData("SET XACT_ABORT ON; SELECT 1/0", "EXECUTION_ERROR", false)]
    [InlineData("SELECT 1/0", "EXECUTION_ERROR", false)]
    [InlineData("COMMIT; INSERT u VALUES (50, 50)", "READONLY_VIOLATION", false)] // Stopped after the COMMIT.
    [InlineData("COMMIT INSERT u VALUES (50, 50) BEGIN TRAN", "READONLY_VIOLATION", true)]
    [InlineData("ROLLBACK INSERT u VALUES (50, 50) BEGIN TRAN", "READONLY_VIOLATION", true)]
    [InlineData("EXEC('COMMIT; INSERT u VALUES (50, 50); BEGIN TRAN')", "READONLY_VIOLATION", true)]
    [InlineData("COMMIT INSERT u VALUES (50, 50) BEGIN TRAN SELECT 1/0", "READONLY_VIOLATION", true)]
    public async Task Layer_2_rolls_back_or_reports(string sql, string? code, bool writes)
    {
        var answer = await _db.Layer2Async(sql);
        Assert.Equal(code, answer.Code());
        Assert.Equal(writes ? 1 : 0, await _db.ScalarAsync<int>("SELECT COUNT(*) FROM u WHERE id = 50"));
        Assert.Equal("[[1]]", (await _db.SqlAsync("SELECT 1", readOnly: true)).Rows());
    }

    [Fact]
    public async Task Concurrent_calls_do_not_disturb_each_other()
    {
        var config = _db.Config(readOnly: true);
        var answers = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => _db.CallAsync(config, ToolKind.ExecuteSql, new { sql = $"SELECT {i} AS n FROM t" })));
        for (var i = 0; i < answers.Length; i++) Assert.Equal($"[[{i}],[{i}],[{i}]]", answers[i].Rows());
    }
}
