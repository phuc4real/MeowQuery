using System.Text.Json;
using MeowQuery.Core.Tools;
using Microsoft.Data.SqlClient;

namespace MeowQuery.Integration.Tests;

public sealed class SqlServerSearchTests(SqlServerFixture server) : IAsyncLifetime
{
    private TestDatabase _db = null!;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync()
    {
        _db = await server.CreateAsync();
        await SqlServerFixture.RunAsync(_db.ConnectionString,
            "CREATE SCHEMA shop",
            "CREATE TABLE shop.Orders (id int NOT NULL CONSTRAINT pk_orders PRIMARY KEY, code nvarchar(20) NOT NULL CONSTRAINT df_code DEFAULT N'x', total decimal(18,4) NULL, note varchar(max) NULL, at datetime2(3) NULL, twice AS (total * 2))",
            "CREATE UNIQUE INDEX ux_code ON shop.Orders (code, at) INCLUDE (note)",
            "CREATE VIEW shop.OrderCodes AS SELECT code FROM shop.Orders",
            "CREATE FUNCTION shop.f() RETURNS int AS BEGIN RETURN 1 END",
            "INSERT shop.Orders (id) VALUES (1)",
            "EXEC sp_addextendedproperty 'MS_Description', N'Đơn hàng', 'SCHEMA', 'shop', 'TABLE', 'Orders'",
            "EXEC sp_addextendedproperty 'MS_Description', N'The code', 'SCHEMA', 'shop', 'TABLE', 'Orders', 'COLUMN', 'code'",
            "EXEC sp_addextendedproperty 'MS_Description', N'Shop things', 'SCHEMA', 'shop'");
    }

    private Task<JsonElement> SearchAsync(object arguments) => _db.CallAsync(_db.Config(), ToolKind.SearchObjects, arguments);

    private async Task<string> ObjectsAsync(object arguments) => (await SearchAsync(arguments)).Data().GetProperty("objects").GetRawText();

    [Fact]
    public async Task Each_type_has_its_shape()
    {
        Assert.Equal("""[{"name":"dbo"},{"name":"shop"}]""", await ObjectsAsync(new { object_type = "schema" }));
        Assert.Equal("""[{"name":"shop","comment":"Shop things"}]""", await ObjectsAsync(new { object_type = "schema", pattern = "SH%", detail_level = "full" }));
        Assert.Equal("""[{"name":"t","schema":"dbo"},{"name":"u","schema":"dbo"},{"name":"Orders","schema":"shop"}]""", await ObjectsAsync(new { object_type = "table" }));
        Assert.Equal("""[{"name":"Orders","schema":"shop","column_count":6,"row_count":1,"comment":"Đơn hàng"}]""", await ObjectsAsync(new { object_type = "table", pattern = "orders", schema = "SHOP", detail_level = "summary" }));
        Assert.Equal("""[{"name":"OrderCodes","schema":"shop","column_count":1,"row_count":null,"comment":null}]""", await ObjectsAsync(new { object_type = "view", detail_level = "summary" }));
        Assert.Equal("""[{"name":"p","schema":"dbo"},{"name":"sp_help_mine","schema":"dbo"}]""", await ObjectsAsync(new { object_type = "procedure" }));
        Assert.Equal("""[{"name":"f","schema":"shop","comment":null}]""", await ObjectsAsync(new { object_type = "function", detail_level = "full" }));
        Assert.Equal("""[{"name":"code","schema":"shop","table":"OrderCodes"},{"name":"code","schema":"shop","table":"Orders"}]""", await ObjectsAsync(new { object_type = "column", pattern = "code" }));
        Assert.Equal("""[{"name":"code","schema":"shop","table":"Orders","type":"nvarchar(20)","nullable":false,"default":"(N'x')","description":"The code"}]""",
            await ObjectsAsync(new { object_type = "column", pattern = "code", schema = "shop", table = "orders", detail_level = "full" }));
        Assert.Equal("""[{"name":"pk_orders","schema":"shop","table":"Orders","columns":["id"],"unique":true,"primary":true},{"name":"ux_code","schema":"shop","table":"Orders","columns":["code","at"],"unique":true,"primary":false}]""",
            await ObjectsAsync(new { object_type = "index", schema = "shop", detail_level = "full" }));
    }

    [Fact]
    public async Task A_full_table_has_its_columns_and_indexes() => Assert.Equal(
        """[{"name":"Orders","schema":"shop","column_count":6,"row_count":1,"comment":"Đơn hàng","columns":[{"name":"id","type":"int","nullable":false,"default":null,"description":null},{"name":"code","type":"nvarchar(20)","nullable":false,"default":"(N'x')","description":"The code"},{"name":"total","type":"decimal(18,4)","nullable":true,"default":null,"description":null},{"name":"note","type":"varchar(max)","nullable":true,"default":null,"description":null},{"name":"at","type":"datetime2(3)","nullable":true,"default":null,"description":null},{"name":"twice","type":"decimal(20,4)","nullable":true,"default":"([total]*(2))","description":null}],"indexes":[{"name":"pk_orders","columns":["id"],"unique":true,"primary":true},{"name":"ux_code","columns":["code","at"],"unique":true,"primary":false}]}]""",
        await ObjectsAsync(new { object_type = "table", schema = "shop", detail_level = "full" }));

    [Fact]
    public async Task Indexes_without_key_columns_are_found()
    {
        await SqlServerFixture.RunAsync(_db.ConnectionString,
            "CREATE TABLE shop.Odd (id int NOT NULL CONSTRAINT pk_odd PRIMARY KEY, x xml, g geography, v int)",
            "CREATE PRIMARY XML INDEX ix_xml ON shop.Odd (x)",
            "CREATE SPATIAL INDEX ix_geo ON shop.Odd (g)",
            "CREATE NONCLUSTERED COLUMNSTORE INDEX ix_store ON shop.Odd (v)");
        var expected = new[] { "ix_geo:g", "ix_store:v", "ix_xml:x", "pk_odd:id" };
        var found = (await SearchAsync(new { object_type = "index", schema = "shop", table = "Odd", detail_level = "full" })).Data().GetProperty("objects");
        Assert.Equal(expected, Names(found));
        var table = (await SearchAsync(new { object_type = "table", pattern = "Odd", detail_level = "full" })).Data().GetProperty("objects")[0];
        Assert.Equal(expected, Names(table.GetProperty("indexes")));

        static IEnumerable<string> Names(JsonElement indexes) =>
            indexes.EnumerateArray().Select(i => $"{i.GetProperty("name").GetString()}:{string.Join(',', i.GetProperty("columns").EnumerateArray().Select(c => c.GetString()))}").Order(StringComparer.Ordinal);
    }

    [Fact]
    public async Task The_limit_and_the_size_cap_are_reported()
    {
        var two = (await SearchAsync(new { object_type = "table", limit = 2 })).Data();
        Assert.Equal((2, true, "limit"), (two.GetProperty("count").GetInt32(), two.GetProperty("truncated").GetBoolean(), two.GetProperty("truncated_reason").GetString()));
        Assert.False((await SearchAsync(new { object_type = "table", limit = 3 })).Data().GetProperty("truncated").GetBoolean());
        var small = await _db.CallAsync(_db.Config(maxChars: 1000), ToolKind.SearchObjects, new { object_type = "table", detail_level = "full" });
        Assert.Equal("size", small.Data().GetProperty("truncated_reason").GetString());
        Assert.True(small.GetRawText().Length <= 1000);
    }

    [Theory]
    [InlineData("""{}""", "'object_type' is required")]
    [InlineData("""{"object_type":"tables"}""", "must be one of")]
    [InlineData("""{"object_type":"column","table":"t"}""", "requires 'schema'")]
    [InlineData("""{"object_type":"table","schema":"dbo","table":"t"}""", "only for")]
    [InlineData("""{"object_type":"table","limit":1001}""", "from 1 to 1000")]
    [InlineData("""{"object_type":"table","limit":0}""", "from 1 to 1000")]
    [InlineData("""{"object_type":"table","patern":"x"}""", "Unknown argument 'patern'")]
    [InlineData("""{"object_type":"table","pattern":5}""", "must be a string")]
    public async Task Bad_arguments_are_named(string arguments, string message)
    {
        var answer = await SearchAsync(JsonDocument.Parse(arguments).RootElement);
        Assert.Equal("VALIDATION_ERROR", answer.Code());
        Assert.Contains(message, answer.Error());
    }

    [Fact]
    public async Task A_login_that_can_only_read_can_use_every_tool()
    {
        var password = "Rd-" + Guid.NewGuid().ToString("N") + "-A1";
        var login = "mq_r_" + Guid.NewGuid().ToString("N");
        await server.CreateLoginAsync(login, password);
        await SqlServerFixture.RunAsync(_db.ConnectionString, $"CREATE USER {login} FOR LOGIN {login}", $"ALTER ROLE db_datareader ADD MEMBER {login}");
        var reader = new TestDatabase(new SqlConnectionStringBuilder(_db.ConnectionString) { UserID = login, Password = password }.ConnectionString);
        var full = await reader.CallAsync(reader.Config(), ToolKind.SearchObjects, new { object_type = "table", schema = "shop", detail_level = "full" });
        Assert.Equal(1, full.Data().GetProperty("objects")[0].GetProperty("row_count").GetInt64());
        Assert.Equal("[[1]]", (await reader.SqlAsync("SELECT id FROM shop.Orders", readOnly: true)).Rows());
        Assert.Equal("EXECUTION_ERROR", (await reader.SqlAsync("DELETE shop.Orders")).Code());

        // Plans need SHOWPLAN, and a plan of a write the right to write (spike S3).
        var noShowplan = await reader.ExplainAsync("SELECT * FROM t", readOnly: true);
        Assert.Equal("EXECUTION_ERROR", noShowplan.Code());
        Assert.Contains("GRANT SHOWPLAN", noShowplan.Error());
        await SqlServerFixture.RunAsync(_db.ConnectionString, $"GRANT SHOWPLAN TO {login}");
        Assert.StartsWith("<ShowPlanXML", (await reader.ExplainAsync("SELECT * FROM t", readOnly: true)).Data().GetProperty("plan").GetString());
        var write = await reader.ExplainAsync("UPDATE t SET v = 1", readOnly: true);
        Assert.Equal("EXECUTION_ERROR", write.Code());
        Assert.Contains("needs the right to make that write", write.Error());
    }
}
