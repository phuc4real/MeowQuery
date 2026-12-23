using System.Text.Json;
using System.Text.Json.Nodes;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Connectors;
using MeowQuery.Core.Results;
using MeowQuery.Core.Sql;
using MeowQuery.Core.Tools;

namespace MeowQuery.Core.Tests;

public sealed class ExplainTests
{
    [Theory]
    [InlineData("SELECT * FROM t WHERE id = 1")]
    [InlineData("(SELECT 1) UNION SELECT 2;")]
    [InlineData("WITH x AS (SELECT 1 AS a) SELECT * FROM x")]
    [InlineData("WITH x AS (SELECT 1 AS a) DELETE t FROM t JOIN x ON t.id = x.a")]
    [InlineData("INSERT t (v) OUTPUT inserted.id INTO u (id) SELECT v FROM t")]
    [InlineData("UPDATE t SET v = 1, [set] = 2 WHERE id = 1")]
    [InlineData("DELETE FROM t WHERE id IN (SELECT id FROM u)")]
    [InlineData("MERGE t USING u ON t.id = u.id WHEN MATCHED THEN UPDATE SET v = u.v WHEN NOT MATCHED THEN INSERT (v) VALUES (u.v) WHEN NOT MATCHED BY SOURCE THEN DELETE;")]
    [InlineData("SELECT * INTO t_copy FROM t")]
    [InlineData("SELECT NEXT VALUE FOR s")]
    [InlineData("SELECT * FROM t OPTION (USE HINT ('FORCE_LEGACY_CARDINALITY_ESTIMATION'))")]
    [InlineData("SELECT * FROM t a INNER MERGE JOIN u b ON a.id = b.id")]
    [InlineData("UPDATE t SET v = 1 DELETE u")]
    public void Sql_server_takes(string sql) => SqlScript.ParseExplain(sql, SqlDialect.TSql);

    [Theory]
    [InlineData("SELECT 1; SELECT 2", "exactly one statement")]
    [InlineData("SELECT 1 COMMIT", "'COMMIT'")]
    [InlineData("UPDATE t SET v = 1 COMMIT", "'COMMIT'")]
    [InlineData("UPDATE t SET v = 1 ROLLBACK; ", "'ROLLBACK'")]
    [InlineData("SELECT 1 BEGIN TRAN", "'BEGIN'")]
    [InlineData("SELECT 1 SET XACT_ABORT ON", "'SET'")]
    [InlineData("SELECT 1 ＣＯＭＭＩＴ", "'COMMIT'")]
    [InlineData("SET SHOWPLAN_XML OFF", "'SET'")]
    [InlineData("EXEC p", "'EXEC'")]
    [InlineData("p", "'p'")]
    [InlineData("INSERT t EXEC p", "'EXEC'")]
    [InlineData("INSERT t EXEC('SELECT 1')", "'EXEC'")]
    [InlineData("SELECT 1 EXEC sp_executesql N'COMMIT'", "'EXEC'")]
    [InlineData("DECLARE @x int = 1 SELECT @x", "'DECLARE'")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 'x', 'SELECT 1')", "'OPENROWSET'")]
    [InlineData("SELECT 1 DBCC FREEPROCCACHE", "'DBCC'")]
    [InlineData("SELECT 1 CHECKPOINT", "'CHECKPOINT'")]
    [InlineData("SELECT 1 WAITFOR DELAY '00:00:05'", "'WAITFOR'")]
    [InlineData("CREATE TABLE x (a int)", "'CREATE'")]
    [InlineData("TRUNCATE TABLE t", "'TRUNCATE'")]
    [InlineData("VALUES (1)", "'VALUES'")]
    [InlineData("SELECT 1 TRUNCATE TABLE t", "'TRUNCATE'")]
    [InlineData("SELECT 1\nGO 2", "GO")]
    public void Sql_server_refuses(string sql, string because)
    {
        var e = Assert.Throws<ToolException>(() => SqlScript.ParseExplain(sql, SqlDialect.TSql));
        Assert.Equal(ErrorCodes.Validation, e.Code);
        Assert.Contains(because, e.Message);
        Assert.Contains("Nothing was executed", e.Message);
    }

    [Theory]
    [InlineData("SELECT * FROM t WHERE v > 1")]
    [InlineData("WITH x AS (INSERT INTO t (v) VALUES (1) RETURNING id) SELECT * FROM x")]
    [InlineData("INSERT INTO t (v) VALUES (nextval('s')) RETURNING id")]
    [InlineData("UPDATE t SET v = 1")]
    [InlineData("DELETE FROM t USING u WHERE t.id = u.id")]
    [InlineData("MERGE INTO t USING u ON t.id = u.id WHEN MATCHED THEN DELETE")]
    [InlineData("SELECT * INTO t_copy FROM t")]
    public void Postgres_takes(string sql) => SqlScript.ParseExplain(sql, SqlDialect.PostgreSql);

    [Theory]
    [InlineData("SELECT 1; SELECT 2", "exactly one statement")]
    [InlineData("EXPLAIN SELECT 1", "'EXPLAIN'")]
    [InlineData("EXPLAIN ANALYZE DELETE FROM t", "'EXPLAIN'")]
    [InlineData("CALL p()", "'CALL'")]
    [InlineData("COPY t FROM STDIN", "'COPY'")]
    [InlineData("CREATE TABLE x AS SELECT 1", "'CREATE'")]
    [InlineData("TABLE t", "'TABLE'")]
    [InlineData("SELECT dblink_exec('x', 'DELETE FROM t')", "'dblink_exec()'")]
    [InlineData("SELECT pg_terminate_backend(1)", "'pg_terminate_backend()'")]
    [InlineData("SELECT setval('s', 1)", "'setval()'")]
    [InlineData("SELECT * FROM U&\"t\"", "U&")]
    public void Postgres_refuses(string sql, string because)
    {
        var e = Assert.Throws<ToolException>(() => SqlScript.ParseExplain(sql, SqlDialect.PostgreSql));
        Assert.Equal(ErrorCodes.Validation, e.Code);
        Assert.Contains(because, e.Message);
    }

    [Fact]
    public void A_plan_that_fits_is_whole()
    {
        var answer = Format(new ExplainResult("xml", ["<ShowPlanXML a=\"1\"/>"], ["note"]), analyze: true);
        Assert.Equal("""{"success":true,"data":{"source_id":"dev","analyze":true,"format":"xml","plan":"<ShowPlanXML a=\"1\"/>","elapsed_ms":null,"rows":null,"truncated":false,"messages":["note"]}}""", answer);
    }

    [Fact]
    public void Several_xml_plans_come_in_order()
    {
        var data = Data(Format(new ExplainResult("xml", ["<a/>", "<b/>"], [])));
        Assert.Equal("<a/>\n<b/>", data.GetProperty("plan").GetString());
    }

    [Fact]
    public void A_json_plan_goes_in_as_json_without_its_spaces()
    {
        var data = Data(Format(new ExplainResult("json", ["[\n  {\n    \"Plan\": {\"Node Type\": \"Seq Scan\", \"Total Cost\": 1.50}\n  }\n]"], [])));
        Assert.Equal("""[{"Plan":{"Node Type":"Seq Scan","Total Cost":1.50}}]""", data.GetProperty("plan").GetRawText());
    }

    [Fact]
    public void A_long_xml_plan_is_cut_as_text_and_the_answer_stays_valid()
    {
        var xml = "<ShowPlanXML>" + string.Concat(Enumerable.Range(0, 2000).Select(i => $"<RelOp NodeId=\"{i}\" Name=\"é\"/>")) + "</ShowPlanXML>";
        var answer = Format(new ExplainResult("xml", [xml], ["m1", "m2"]), maxChars: 5_000);
        Assert.InRange(answer.Length, 4_000, 5_000);
        var data = Data(answer);
        Assert.True(data.GetProperty("truncated").GetBoolean());
        Assert.Equal("size", data.GetProperty("truncated_reason").GetString());
        Assert.StartsWith(data.GetProperty("plan").GetString()!, xml);
    }

    [Fact]
    public void A_long_json_plan_loses_its_last_deepest_nodes_and_stays_json()
    {
        var answer = Format(new ExplainResult("json", [JsonPlan(depth: 4, width: 4)], []), maxChars: 3_000);
        Assert.True(answer.Length <= 3_000, answer.Length.ToString());
        var data = Data(answer);
        Assert.True(data.GetProperty("truncated").GetBoolean());
        var root = JsonNode.Parse(data.GetProperty("plan").GetRawText())![0]!["Plan"]!;
        Assert.Equal("n", (string)root["Node Type"]!);
        Assert.Contains(ExplainFormatter.OmittedKey, data.GetProperty("plan").GetRawText());
        // Taken from the end, deepest first: what is left is the start of the tree, so its first leaf is still there.
        Assert.Equal("n4", (string)root["Plans"]![0]!["Plans"]![0]!["Plans"]![0]!["Plans"]![0]!["Node Type"]!);
        Assert.InRange(answer.Length, 2_800, 3_000);
    }

    [Fact]
    public void Messages_give_way_to_the_plan()
    {
        var messages = Enumerable.Range(0, 50).Select(i => new string('m', 100)).ToList();
        var data = Data(Format(new ExplainResult("xml", [new string('p', 1500)], messages), maxChars: 3_000));
        Assert.False(data.GetProperty("truncated").GetBoolean());
        Assert.InRange(data.GetProperty("messages").GetArrayLength(), 1, 14);
        Assert.Equal(50, data.GetProperty("messages").GetArrayLength() + data.GetProperty("messages_left_out").GetInt32());
    }

    [Fact]
    public async Task Analyze_on_a_read_only_tool_is_refused_before_the_database()
    {
        var connector = new FakeConnector();
        var answer = await CallAsync(connector, readOnly: true, new() { ["sql"] = "SELECT 1", ["analyze"] = true });
        Assert.Equal(ErrorCodes.ReadOnlyViolation, answer.Code);
        Assert.Null(connector.Request);
    }

    [Theory]
    [InlineData(true, "{\"sql\":\"UPDATE t SET v = 1\"}", false)]
    [InlineData(true, "{\"sql\":\"SELECT 1\",\"analyze\":false}", false)]
    [InlineData(false, "{\"sql\":\"DELETE FROM t\",\"analyze\":true}", true)]
    [InlineData(false, "{\"sql\":\"SELECT 1\",\"analyze\":null}", false)]
    public async Task Calls_reach_the_connector(bool readOnly, string arguments, bool analyze)
    {
        var connector = new FakeConnector();
        await CallAsync(connector, readOnly, JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments)!);
        Assert.Equal(analyze, connector.Request!.Analyze);
    }

    [Theory]
    [InlineData("{\"sql\":\"SELECT 1\",\"analyze\":\"yes\"}", "'analyze' must be true or false")]
    [InlineData("{\"sql\":\"SELECT 1\",\"verbose\":true}", "Unknown argument 'verbose'. Known: sql, analyze.")]
    [InlineData("{\"analyze\":true}", "'sql' is required")]
    [InlineData("{\"sql\":\"EXEC p\"}", "'EXEC'")]
    public async Task Bad_arguments_are_refused(string arguments, string because)
    {
        var connector = new FakeConnector();
        var answer = await CallAsync(connector, readOnly: false, JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments)!);
        Assert.Equal(ErrorCodes.Validation, answer.Code);
        Assert.Contains(because, answer.Message);
        Assert.Null(connector.Request);
    }

    private static string Format(ExplainResult result, bool analyze = false, int maxChars = 80_000) =>
        ExplainFormatter.Format("dev", analyze, result, maxChars).Json;

    private static JsonElement Data(string answer) => JsonDocument.Parse(answer).RootElement.GetProperty("data");

    /// <summary>A tree of the shape PostgreSQL writes, each node with some text so that it has weight.</summary>
    private static string JsonPlan(int depth, int width)
    {
        JsonObject Node(int level)
        {
            var node = new JsonObject { ["Node Type"] = level == 0 ? "n" : $"n{level}", ["Relation Name"] = new string('r', 30), ["Total Cost"] = 12.5 };
            if (level < depth) node["Plans"] = new JsonArray([.. Enumerable.Range(0, width).Select(_ => (JsonNode)Node(level + 1))]);
            return node;
        }
        return new JsonArray(new JsonObject { ["Plan"] = Node(0) }).ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static async Task<(string? Code, string Message)> CallAsync(FakeConnector connector, bool readOnly, Dictionary<string, object?> arguments)
    {
        var config = new MeowQueryConfig
        {
            Defaults = new DefaultsConfig(400, 40, 15),
            Sources = [new SourceConfig { Id = "dev", Engine = DbEngine.SqlServer, Host = "h", User = "u" }],
            Tools = [new ToolConfig("explain_sql", "dev", readOnly, null)],
            ToolNameSuffix = ToolNameSuffix.Auto, MaxResponseChars = 80_000,
            Masking = new MaskingConfig(), Audit = new AuditConfig(false, "", AuditRolling.Day, 1, 1, AuditSqlText.Full),
        };
        var tool = new ToolRegistry(config).Tools.Single();
        var dispatcher = new ToolDispatcher(config, _ => connector);
        try
        {
            var response = await dispatcher.CallAsync(tool, arguments.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value)), default);
            return (null, response.Json);
        }
        catch (ToolException e)
        {
            return (e.Code, e.Message);
        }
    }

    private sealed class FakeConnector : IDbConnector
    {
        public ExplainRequest? Request { get; private set; }

        public Task<ExplainResult> ExplainAsync(ExplainRequest request, CancellationToken ct)
        {
            Request = request;
            return Task.FromResult(new ExplainResult("xml", ["<p/>"], []));
        }

        public Task<ToolResponse> ExecuteAsync(ExecuteRequest request, CancellationToken ct) => throw new NotSupportedException();

        public Task<SearchResult> SearchAsync(SearchRequest request, CancellationToken ct) => throw new NotSupportedException();

        public Task CheckAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
