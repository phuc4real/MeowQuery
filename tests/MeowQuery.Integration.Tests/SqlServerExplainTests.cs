using System.Diagnostics;
using System.Text.Json;
using MeowQuery.Connectors.SqlServer;
using MeowQuery.Core.Connectors;
using MeowQuery.Core.Sql;
using MeowQuery.Core.Tools;
using Microsoft.Data.SqlClient;

namespace MeowQuery.Integration.Tests;

/// <summary>explain_sql on SQL Server (FR-2.5), and the findings of spike S3.</summary>
public sealed class SqlServerExplainTests(SqlServerFixture server) : IAsyncLifetime
{
    private TestDatabase _db = null!;

    public async ValueTask InitializeAsync()
    {
        _db = await server.CreateAsync();
        await SqlServerFixture.RunAsync(_db.ConnectionString,
            "CREATE TABLE dbo.side (n int)",
            "CREATE TABLE dbo.guarded (v int)",
            "INSERT dbo.guarded VALUES (1)",
            "CREATE TRIGGER dbo.u_ins ON dbo.u AFTER INSERT AS BEGIN INSERT dbo.side VALUES (1); PRINT 'trigger ran'; END",
            "CREATE TRIGGER dbo.guarded_del ON dbo.guarded INSTEAD OF DELETE AS BEGIN THROW 50001, 'no deletes', 1; END");
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Theory]
    [InlineData("SELECT * FROM t WHERE v > 1")]
    [InlineData("INSERT t (v) VALUES (42)")]
    [InlineData("UPDATE t SET v = v + 1")]
    [InlineData("DELETE t")]
    [InlineData("MERGE t USING u ON t.id = u.id WHEN MATCHED THEN UPDATE SET v = 0 WHEN NOT MATCHED THEN INSERT (v) VALUES (u.v);")]
    [InlineData("SELECT NEXT VALUE FOR s")]
    [InlineData("INSERT u (id, v) VALUES (5, 5)")]
    [InlineData("SELECT * INTO t_copy FROM t")]
    public async Task An_estimated_plan_never_runs_the_statement(string sql)
    {
        foreach (var readOnly in new[] { true, false })
        {
            var before = await StateAsync() + await SideAsync();
            var answer = await _db.ExplainAsync(sql, readOnly: readOnly);
            var data = answer.Data();
            Assert.Equal(("xml", false, false), (data.GetProperty("format").GetString(), data.GetProperty("analyze").GetBoolean(), data.GetProperty("truncated").GetBoolean()));
            Assert.StartsWith("<ShowPlanXML", data.GetProperty("plan").GetString());
            Assert.DoesNotContain("RunTimeCountersPerThread", data.GetProperty("plan").GetString());
            Assert.Equal(before, await StateAsync() + await SideAsync());
        }
    }

    [Fact]
    public async Task Analyze_gives_the_actual_plan_and_no_rows()
    {
        var data = (await _db.ExplainAsync("SELECT * FROM t WHERE v > 1", analyze: true)).Data();
        var plan = data.GetProperty("plan").GetString()!;
        Assert.True(data.GetProperty("analyze").GetBoolean());
        Assert.Contains("RunTimeCountersPerThread", plan);
        Assert.Contains("ActualRows=\"2\"", plan);
        Assert.DoesNotContain("một", data.GetRawText());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("rows").ValueKind);
    }

    [Theory]
    [InlineData("UPDATE t SET v = 100, name = N'x'")]
    [InlineData("DELETE t WHERE id > 1")]
    [InlineData("MERGE t USING u ON t.id = u.id WHEN MATCHED THEN DELETE;")]
    [InlineData("UPDATE t SET v = 1 DELETE u")]
    public async Task Analyze_leaves_the_data_as_it_was(string sql)
    {
        var before = await StateAsync();
        var answer = await _db.ExplainAsync(sql, analyze: true);
        Assert.Contains("ActualRows", answer.Data().GetProperty("plan").GetString());
        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task Analyze_gives_a_plan_for_each_statement_that_ran_and_rolls_back_a_trigger()
    {
        var answer = await _db.ExplainAsync("INSERT u (id, v) VALUES (7, 7)", analyze: true);
        var plan = answer.Data().GetProperty("plan").GetString()!;
        Assert.Equal(2, plan.Split("<ShowPlanXML").Length - 1);
        Assert.Equal("""["trigger ran"]""", answer.Data().GetProperty("messages").GetRawText());
        Assert.Equal(("0", 1), (await SideAsync(), await _db.ScalarAsync<int>("SELECT COUNT(*) FROM u")));
    }

    [Fact]
    public async Task Analyze_uses_up_identity_values_as_documented()
    {
        var identity = await _db.ScalarAsync<decimal>("SELECT IDENT_CURRENT('dbo.t')");
        await _db.ExplainAsync("INSERT t (v) VALUES (5)", analyze: true);
        Assert.Equal((identity + 1, 3), (await _db.ScalarAsync<decimal>("SELECT IDENT_CURRENT('dbo.t')"), await _db.ScalarAsync<int>("SELECT COUNT(*) FROM t")));
    }

    [Fact]
    public async Task A_trigger_that_throws_ends_the_transaction_and_the_error_is_the_databases()
    {
        var answer = await _db.ExplainAsync("DELETE guarded", analyze: true);
        Assert.Equal("EXECUTION_ERROR", answer.Code());
        Assert.Contains("no deletes", answer.Error());
        Assert.Equal(1, await _db.ScalarAsync<int>("SELECT COUNT(*) FROM guarded"));
        Assert.Equal("[[1]]", (await _db.SqlAsync("SELECT @@TRANCOUNT + 1")).Rows());
    }

    [Fact]
    public async Task Analyze_on_a_read_only_tool_is_refused()
    {
        var before = await StateAsync();
        var answer = await _db.ExplainAsync("DELETE t", analyze: true, readOnly: true);
        Assert.Equal("READONLY_VIOLATION", answer.Code());
        Assert.Equal(before, await StateAsync());
    }

    [Theory]
    [InlineData("SELECT 1; SELECT 2")]
    [InlineData("UPDATE t SET v = 1 COMMIT")]
    [InlineData("EXEC p")]
    [InlineData("SET SHOWPLAN_XML OFF")]
    public async Task What_explain_sql_does_not_take_never_reaches_the_server(string sql)
    {
        var before = await StateAsync();
        foreach (var analyze in new[] { false, true }) Assert.Equal("VALIDATION_ERROR", (await _db.ExplainAsync(sql, analyze)).Code());
        Assert.Equal(before, await StateAsync());
    }

    [Theory]
    [InlineData("COMMIT; INSERT t (v) VALUES (50)")]
    [InlineData("BEGIN TRAN; INSERT t (v) VALUES (51); COMMIT")]
    [InlineData("SET IMPLICIT_TRANSACTIONS ON; USE master; SELECT 1")]
    [InlineData("SET SHOWPLAN_XML OFF")]
    public async Task Below_the_classifier_nothing_runs_under_showplan(string sql)
    {
        var before = await StateAsync();
        var answer = await Layer2Async(sql, analyze: false);
        Assert.NotEqual("READONLY_VIOLATION", answer.Code());
        Assert.Equal(before, await StateAsync());
        Assert.Equal("[[1]]", (await _db.SqlAsync("SELECT 1")).Rows());
    }

    [Fact]
    public async Task Below_the_classifier_a_commit_in_analyze_is_reported()
    {
        var answer = await Layer2Async("UPDATE t SET v = 60 WHERE id = 1 COMMIT", analyze: true);
        Assert.Equal("READONLY_VIOLATION", answer.Code());
        Assert.Contains("may have been kept", answer.Error());
    }

    [Fact]
    public async Task Showplan_is_off_for_the_next_call_on_the_pooled_connection()
    {
        var config = _db.Config();
        await _db.CallAsync(config, ToolKind.ExplainSql, new { sql = "SELECT * FROM t" });
        await _db.CallAsync(config, ToolKind.ExplainSql, new { sql = "SELECT * FROM nope" });
        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => _db.CallAsync(config, ToolKind.ExecuteSql, new { sql = "SELECT COUNT(*) FROM t" })));
        Assert.All(answers, a => Assert.Equal("[[3]]", a.Rows()));
    }

    [Fact]
    public async Task A_missing_object_is_the_databases_error()
    {
        var answer = await _db.ExplainAsync("SELECT * FROM nope");
        Assert.Equal("EXECUTION_ERROR", answer.Code());
        Assert.Contains("Invalid object name 'nope'", answer.Error());
    }

    [Fact]
    public async Task A_slow_analyze_times_out_and_the_next_call_works()
    {
        const string slow = "WITH n AS (SELECT 1 AS n UNION ALL SELECT n + 1 FROM n) SELECT n FROM n WHERE n < 0 OPTION (MAXRECURSION 0)";
        var watch = Stopwatch.StartNew();
        var answer = await _db.ExplainAsync(slow, analyze: true, timeout: 2);
        Assert.Equal("TIMEOUT", answer.Code());
        Assert.InRange(watch.Elapsed.TotalSeconds, 1.5, 12);
        Assert.StartsWith("<ShowPlanXML", (await _db.ExplainAsync(slow)).Data().GetProperty("plan").GetString());
    }

    [Fact]
    public async Task A_large_plan_is_cut_and_the_answer_stays_valid()
    {
        var sql = "SELECT * FROM t a " + string.Concat(Enumerable.Range(1, 12).Select(i => $"JOIN t t{i} ON t{i}.id = a.id ")) + "WHERE a.v > 1";
        var whole = (await _db.ExplainAsync(sql)).Data().GetProperty("plan").GetString()!;
        var answer = await _db.ExplainAsync(sql, maxChars: 4_000);
        Assert.True(answer.GetRawText().Length <= 4_000);
        var data = answer.Data();
        Assert.Equal((true, "size"), (data.GetProperty("truncated").GetBoolean(), data.GetProperty("truncated_reason").GetString()));
        // The compile time and memory differ from call to call, so only the length and the start can be compared.
        var cut = data.GetProperty("plan").GetString()!;
        Assert.True(cut.Length < whole.Length);
        Assert.Equal(whole[..60], cut[..60]);
    }

    /// <summary>What a statement here could change, in this database only: logins are the whole server's, and other test classes,
    /// which run at the same time, make some.</summary>
    private Task<string> StateAsync() => _db.ScalarAsync<string>("""
        SELECT CONCAT((SELECT COUNT(*) FROM dbo.t), '/', (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.t), '/', (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.u), '/',
            (SELECT COUNT(*) FROM dbo.side), '/', (SELECT COUNT(*) FROM sys.objects), '/', (SELECT MAX(modify_date) FROM sys.objects WHERE is_ms_shipped = 0), '/',
            IDENT_CURRENT('dbo.t'), '/', (SELECT CAST(last_used_value AS int) FROM sys.sequences), '/', (SELECT COUNT(*) FROM sys.database_permissions))
        """);

    private Task<string> SideAsync() => _db.ScalarAsync<int>("SELECT COUNT(*) FROM side").ContinueWith(t => t.Result.ToString());

    /// <summary>The connector with the classifier left out: layer 2 and the escape check alone.</summary>
    private Task<JsonElement> Layer2Async(string sql, bool analyze)
    {
        var config = _db.Config();
        var statement = new SqlStatement(sql, SqlScript.Parse(sql, SqlDialect.TSql, readOnly: false).SelectMany(s => s.Tokens).ToList());
        return TestDatabase.AnswerAsync(config, async () =>
        {
            var result = await new SqlServerConnector(config.Sources[0], config.Defaults).ExplainAsync(new ExplainRequest(statement, analyze), default);
            return Core.Results.ExplainFormatter.Format("dev", analyze, result, 80_000);
        });
    }
}
