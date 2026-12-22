using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeowQuery.Core.Tools;

namespace MeowQuery.Integration.Tests;

public sealed class Postgres13ExplainTests(PostgresFixture server) : PostgresExplainTests(server, 13);

public sealed class Postgres17ExplainTests(PostgresFixture server) : PostgresExplainTests(server, 17);

/// <summary>explain_sql on PostgreSQL (FR-2.5), and the findings of spike S3.</summary>
public abstract class PostgresExplainTests(PostgresFixture server, int version) : IAsyncLifetime
{
    private PostgresDatabase _db = null!;

    public async ValueTask InitializeAsync()
    {
        _db = await server.CreateAsync(version);
        await _db.RunAsync(
            "CREATE TABLE side (n int)",
            "CREATE FUNCTION trg() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN INSERT INTO side VALUES (1); RAISE NOTICE ''trigger ran''; RETURN NEW; END'",
            "CREATE TRIGGER u_ins AFTER INSERT ON u FOR EACH ROW EXECUTE FUNCTION trg()");
    }

    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("SELECT * FROM t WHERE v > 1")]
    [InlineData("INSERT INTO t (v) VALUES (42)")]
    [InlineData("UPDATE t SET v = v + 1")]
    [InlineData("DELETE FROM t")]
    [InlineData("SELECT nextval('s')")]
    [InlineData("SELECT writes(5)")]
    [InlineData("INSERT INTO u VALUES (5, 5)")]
    [InlineData("WITH x AS (DELETE FROM u RETURNING id) SELECT * FROM x")]
    [InlineData("SELECT * INTO t_copy FROM t")]
    public async Task An_estimated_plan_never_runs_the_statement(string sql)
    {
        foreach (var readOnly in new[] { true, false })
        {
            var before = await StateAsync();
            var data = (await _db.ExplainAsync(sql, readOnly: readOnly)).Data();
            Assert.Equal(("json", false, false), (data.GetProperty("format").GetString(), data.GetProperty("analyze").GetBoolean(), data.GetProperty("truncated").GetBoolean()));
            var plan = data.GetProperty("plan");
            Assert.Equal(JsonValueKind.Array, plan.ValueKind);
            Assert.False(plan[0].GetProperty("Plan").TryGetProperty("Actual Rows", out _));
            Assert.Equal(before, await StateAsync());
        }
    }

    [Fact]
    public async Task Merge_has_a_plan_from_15()
    {
        var answer = await _db.ExplainAsync("MERGE INTO t USING u ON t.id = u.id WHEN MATCHED THEN DELETE");
        if (version < 15) Assert.Equal("EXECUTION_ERROR", answer.Code());
        else Assert.Equal("ModifyTable", answer.Data().GetProperty("plan")[0].GetProperty("Plan").GetProperty("Node Type").GetString());
    }

    [Fact]
    public async Task Analyze_gives_the_actual_plan_and_no_rows()
    {
        var data = (await _db.ExplainAsync("SELECT * FROM t WHERE v > 1", analyze: true)).Data();
        var top = data.GetProperty("plan")[0];
        Assert.Equal(2, top.GetProperty("Plan").GetProperty("Actual Rows").GetInt32());
        Assert.True(top.TryGetProperty("Execution Time", out _));
        Assert.DoesNotContain("một", data.GetRawText());
    }

    [Theory]
    [InlineData("UPDATE t SET v = 100, name = 'x'")]
    [InlineData("DELETE FROM t WHERE id > 1")]
    [InlineData("SELECT writes(9)")]
    [InlineData("WITH x AS (DELETE FROM u RETURNING id) SELECT * FROM x")]
    public async Task Analyze_leaves_the_data_as_it_was(string sql)
    {
        var before = await StateAsync();
        var data = (await _db.ExplainAsync(sql, analyze: true)).Data();
        Assert.True(data.GetProperty("plan")[0].GetProperty("Plan").TryGetProperty("Actual Rows", out _));
        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task Analyze_rolls_back_a_trigger_and_keeps_its_notice()
    {
        var answer = await _db.ExplainAsync("INSERT INTO u VALUES (7, 7)", analyze: true);
        Assert.Equal("""["trigger ran"]""", answer.Data().GetProperty("messages").GetRawText());
        Assert.Equal((0L, 1L), (await _db.ScalarAsync<long>("SELECT count(*) FROM side"), await _db.ScalarAsync<long>("SELECT count(*) FROM u")));
    }

    [Fact]
    public async Task Analyze_moves_sequences_as_documented()
    {
        var before = await _db.ScalarAsync<long>("SELECT last_value FROM t_id_seq");
        await _db.ExplainAsync("INSERT INTO t (v) VALUES (5)", analyze: true);
        Assert.Equal((before + 1, 3L), (await _db.ScalarAsync<long>("SELECT last_value FROM t_id_seq"), await _db.ScalarAsync<long>("SELECT count(*) FROM t")));
    }

    [Fact]
    public async Task Analyze_on_a_read_only_tool_is_refused()
    {
        var before = await StateAsync();
        Assert.Equal("READONLY_VIOLATION", (await _db.ExplainAsync("DELETE FROM t", analyze: true, readOnly: true)).Code());
        Assert.Equal(before, await StateAsync());
    }

    [Theory]
    [InlineData("SELECT 1; SELECT 2")]
    [InlineData("EXPLAIN ANALYZE DELETE FROM t")]
    [InlineData("CALL p()")]
    [InlineData("SELECT dblink_exec('x', 'DELETE FROM t')")]
    public async Task What_explain_sql_does_not_take_never_reaches_the_server(string sql)
    {
        var before = await StateAsync();
        foreach (var analyze in new[] { false, true }) Assert.Equal("VALIDATION_ERROR", (await _db.ExplainAsync(sql, analyze)).Code());
        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task A_parameter_is_the_databases_error_and_the_next_call_works()
    {
        var config = _db.Config();
        var answer = await _db.CallAsync(config, ToolKind.ExplainSql, new { sql = "SELECT * FROM t WHERE id = $1" });
        Assert.Contains(answer.Code(), new[] { "EXECUTION_ERROR", "SOURCE_UNAVAILABLE" });
        Assert.Equal("[[3]]", (await _db.CallAsync(config, ToolKind.ExecuteSql, new { sql = "SELECT count(*) FROM t" })).Rows());
    }

    [Fact]
    public async Task An_error_names_its_line()
    {
        var answer = await _db.ExplainAsync("SELECT *\nFROM nope");
        Assert.Equal("EXECUTION_ERROR", answer.Code());
        Assert.Contains("line 2", answer.Error());
    }

    [Fact]
    public async Task A_slow_analyze_times_out_and_the_next_call_works()
    {
        var watch = Stopwatch.StartNew();
        var answer = await _db.ExplainAsync("SELECT pg_sleep(30)", analyze: true, timeout: 2);
        Assert.Equal("TIMEOUT", answer.Code());
        Assert.InRange(watch.Elapsed.TotalSeconds, 1.5, 12);
        Assert.Equal("Result", (await _db.ExplainAsync("SELECT pg_sleep(30)")).Data().GetProperty("plan")[0].GetProperty("Plan").GetProperty("Node Type").GetString());
    }

    [Fact]
    public async Task A_large_plan_loses_nodes_and_stays_json()
    {
        var sql = "SELECT * FROM t a " + string.Concat(Enumerable.Range(1, 12).Select(i => $"JOIN t t{i} ON t{i}.id = a.id ")) + "WHERE a.v > 1";
        var whole = (await _db.ExplainAsync(sql)).Data().GetProperty("plan").GetRawText();
        var answer = await _db.ExplainAsync(sql, maxChars: 4_000);
        Assert.True(whole.Length > 4_000, whole.Length.ToString());
        Assert.True(answer.GetRawText().Length <= 4_000);
        var data = answer.Data();
        Assert.Equal((true, "size"), (data.GetProperty("truncated").GetBoolean(), data.GetProperty("truncated_reason").GetString()));
        Assert.Contains("Plans Omitted", JsonNode.Parse(data.GetProperty("plan").GetRawText())!.ToJsonString());
    }

    /// <summary>What a statement here could change, in this database only: roles are the whole server's, and other test classes,
    /// which run at the same time, make some.</summary>
    private Task<string> StateAsync() => _db.ScalarAsync<string>("""
        SELECT concat_ws('/', (SELECT string_agg(t::text, ',' ORDER BY id) FROM t), (SELECT string_agg(u::text, ',' ORDER BY id) FROM u),
            (SELECT count(*) FROM side), (SELECT last_value::text || is_called FROM s), (SELECT last_value::text || is_called FROM t_id_seq),
            (SELECT md5(string_agg(concat(oid, relname, relacl), ',' ORDER BY oid)) FROM pg_class))
        """);
}
