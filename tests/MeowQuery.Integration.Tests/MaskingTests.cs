using System.Diagnostics;
using System.Text.Json;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Tools;

namespace MeowQuery.Integration.Tests;

public sealed class SqlServerMaskingTests(SqlServerFixture server, ITestOutputHelper output) : MaskingTests(output)
{
    private TestDatabase _db = null!;

    protected override string Schema => "dbo";
    protected override string Id => "dev";

    public override async ValueTask InitializeAsync()
    {
        _db = await server.CreateAsync();
        await SqlServerFixture.RunAsync(_db.ConnectionString, [.. Setup("nvarchar(100)"), Wide("SELECT TOP 1000 ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_columns a CROSS JOIN sys.all_columns b", "nvarchar(100)")]);
    }

    protected override MeowQueryConfig Config(Dictionary<string, string> masking) => _db.Config(maxRows: 1000, maxChars: 10_000_000, masking: masking);

    protected override Task<JsonElement> CallAsync(ToolKind kind, object arguments, MeowQueryConfig config) => _db.CallAsync(config, kind, arguments);

    [Fact]
    public async Task A_view_shows_the_table_behind_it_and_temporary_tables_go_by_name()
    {
        Assert.Equal("""[["***"]]""", (await SqlAsync("SELECT hidden AS x FROM people_view", Pii)).Rows());
        Assert.Equal("""[["***"]]""", (await SqlAsync("SELECT hidden AS x FROM people_view", Rule("dev.dbo.people_view.hidden"))).Rows());
        Assert.Equal("""[["***"]]""", (await SqlAsync("SELECT ssn INTO #copy FROM people; SELECT ssn AS x FROM #copy", BestEffort(Rule("dev.dbo.people.ssn")))).Rows(1));
        Assert.Equal("""[["***"]]""", (await SqlAsync("INSERT people (id, ssn) OUTPUT inserted.ssn VALUES (3, '1')", Rule("dev.dbo.people.ssn"))).Rows());
    }

    [Fact]
    public async Task Asking_for_the_origins_leaves_the_session_as_it_was()
    {
        // Three rows, as the question about the origins gives one row per column.
        Assert.Equal("[[3]]", (await SqlAsync("INSERT people (id) VALUES (7), (8), (9); SELECT @@ROWCOUNT", Pii)).Rows(1));
        Assert.Equal("""[["***"]]""", (await SqlAsync("SELECT ssn AS a INTO fresh FROM people WHERE id = 1; SELECT ssn AS x FROM people WHERE id = 1; SELECT @@ROWCOUNT", BestEffort(Pii))).Rows(1));
        Assert.Contains("nope", (await SqlAsync("SELECT * FROM nope", Pii)).Error());
    }
}

public sealed class Postgres13MaskingTests(PostgresFixture server, ITestOutputHelper output) : PostgresMaskingTests(server, output, 13);

public sealed class Postgres17MaskingTests(PostgresFixture server, ITestOutputHelper output) : PostgresMaskingTests(server, output, 17);

public abstract class PostgresMaskingTests(PostgresFixture server, ITestOutputHelper output, int version) : MaskingTests(output)
{
    private PostgresDatabase _db = null!;

    protected override string Schema => "public";
    protected override string Id => "pg";

    public override async ValueTask InitializeAsync()
    {
        _db = await server.CreateAsync(version);
        await _db.RunAsync([.. Setup("text"), Wide("SELECT n FROM generate_series(1, 1000) n", "text")]);
    }

    protected override MeowQueryConfig Config(Dictionary<string, string> masking) => _db.Config(maxRows: 1000, maxChars: 10_000_000, masking: masking);

    protected override Task<JsonElement> CallAsync(ToolKind kind, object arguments, MeowQueryConfig config) => _db.CallAsync(config, kind, arguments);

    [Fact]
    public async Task A_view_and_a_temporary_table_go_by_name()
    {
        // The server names the view, not what is behind it.
        Assert.Equal("""[["***"]]""", (await SqlAsync("SELECT ssn AS x FROM people_view", Rule("pg.public.people.ssn"))).Rows());
        Assert.Equal("""[["***"]]""", (await SqlAsync("CREATE TEMP TABLE copy AS SELECT ssn FROM people; SELECT ssn FROM copy", BestEffort(Rule("pg.public.people.ssn")))).Rows(1));
        Assert.Equal("""[["***"]]""", (await SqlAsync("INSERT INTO people (id, ssn) VALUES (3, '1') RETURNING ssn AS x", Rule("pg.public.people.ssn"))).Rows());
    }

    [Fact]
    public async Task A_column_renamed_in_the_same_call_is_masked()
    {
        var answer = await SqlAsync("SELECT notes AS x FROM people; ALTER TABLE people RENAME COLUMN notes TO passport_number; SELECT passport_number AS x FROM people", BestEffort(Pii));
        Assert.Equal(("""[["free"]]""", """[["***"]]"""), (answer.Rows(), answer.Rows(2)));
    }
}

/// <summary>FR-10 on one table with a column of each PII category, all of it made up. What strict masking refuses is in StrictMaskingTests.</summary>
public abstract class MaskingTests(ITestOutputHelper output) : IAsyncLifetime
{
    protected static readonly Dictionary<string, string> Pii = new() { ["Enabled"] = "true", ["Presets__0"] = "pii" };
    private static readonly Dictionary<string, string> Off = [];

    protected abstract string Schema { get; }
    protected abstract string Id { get; }

    /// <summary>A UNION has no origin, so there only the name in the result counts: a limit of best-effort masking.</summary>
    protected virtual string UnionRows => """[["123-45-6789"]]""";

    public abstract ValueTask InitializeAsync();

    protected virtual void Clean() { }

    public ValueTask DisposeAsync()
    {
        Clean();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    protected abstract MeowQueryConfig Config(Dictionary<string, string> masking);

    protected abstract Task<JsonElement> CallAsync(ToolKind kind, object arguments, MeowQueryConfig config);

    private Task<JsonElement> CallAsync(ToolKind kind, object arguments, Dictionary<string, string> masking) => CallAsync(kind, arguments, Config(masking));

    protected Task<JsonElement> SqlAsync(string sql, Dictionary<string, string> masking) => CallAsync(ToolKind.ExecuteSql, new { sql }, masking);

    protected static Dictionary<string, string> Rule(string match, string strategy = "full") => new()
    {
        ["Enabled"] = "true", ["HashSalt"] = "salt", ["Rules__0__Match"] = match, ["Rules__0__Strategy"] = strategy,
    };

    protected static Dictionary<string, string> BestEffort(Dictionary<string, string> masking) => new(masking) { ["Mode"] = "best-effort" };

    protected static string[] Setup(string text) =>
    [
        $"CREATE TABLE people (id int, email {text}, phone {text}, ssn {text}, full_name {text}, date_of_birth date, street_address {text}, ip_address {text}, card_number {text}, notes {text}, total decimal(9,2))",
        "INSERT INTO people VALUES (1, 'john.doe@acme.test', '0912345678', '123-45-6789', 'Jane Roe', '1990-01-02', '1 Fake St', '10.0.0.1', '4111111111111111', 'free', 12.50)",
        $"CREATE TABLE products (id int, name {text}, full_name {text})",
        "INSERT INTO products VALUES (1, 'Lamp', 'Desk lamp')",
        "CREATE VIEW people_view AS SELECT id, ssn, ssn AS hidden FROM people",
    ];

    /// <summary>1,000 rows of 20 columns, 4 of them PII.</summary>
    protected static string Wide(string numbers, string text)
    {
        string[] names = ["email", "phone", "full_name", "ssn", .. Enumerable.Range(1, 16).Select(i => $"c{i}")];
        return $"{(text == "text" ? "CREATE TABLE wide AS " : "")}SELECT {string.Join(", ", names.Select(n => $"CAST('some value 12345' AS {text}) AS {n}"))} {(text == "text" ? "" : "INTO wide ")}FROM ({numbers}) q";
    }

    [Fact]
    public async Task The_preset_masks_a_column_of_each_category()
    {
        const string masked = """[[1,"j***@acme.test","******5678","***","J*******","<masked:date>","***","***","************1111","free",""";
        Assert.StartsWith(masked, (await SqlAsync("SELECT * FROM people", Pii)).Rows());
        Assert.StartsWith(masked, (await SqlAsync("SELECT id AS a, email AS b, phone AS c, ssn AS d, full_name AS e, date_of_birth AS f, street_address AS g, ip_address AS h, card_number AS i, notes AS j, total AS k FROM people", Pii)).Rows());
        Assert.Equal("""[[1,"Lamp"]]""", (await SqlAsync("SELECT id, name FROM products", Pii)).Rows());
        Assert.Contains("john.doe@acme.test", (await SqlAsync("SELECT * FROM people", Off)).Rows());
    }

    [Theory]
    [InlineData("WITH q AS (SELECT ssn AS x FROM people) SELECT x AS y FROM q")]
    [InlineData("SELECT z.y FROM (SELECT p.ssn AS y FROM people p JOIN products q ON q.id = p.id) z")]
    [InlineData("SELECT ssn AS x FROM people UNION ALL SELECT ssn FROM people WHERE 1 = 0")]
    [InlineData("SELECT DISTINCT ssn AS ssn FROM people")]
    public async Task Renamed_columns_are_followed(string sql)
    {
        const string masked = """[["***"]]""";
        Assert.Equal(sql.Contains("UNION") ? UnionRows : masked, (await SqlAsync(sql, BestEffort(Pii))).Rows());
        var strict = await SqlAsync(sql, Pii);
        if (sql.Contains("DISTINCT")) Assert.Equal("MASKING_VIOLATION", strict.Code());
        else Assert.Equal(masked, strict.Rows());
    }

    [Fact]
    public async Task The_answer_names_the_masked_columns()
    {
        foreach (var masking in new[] { Pii, BestEffort(Pii) })
        {
            Assert.Equal("""["x","email"]""", (await SqlAsync("SELECT id, ssn AS x, email FROM people", masking)).Statement().GetProperty("masked").GetRawText());
            Assert.False((await SqlAsync("SELECT id FROM people", masking)).Statement().TryGetProperty("masked", out _));
        }
        Assert.False((await SqlAsync("SELECT email FROM people", Off)).Statement().TryGetProperty("masked", out _));
    }

    [Fact]
    public async Task Vietnamese_names_are_known_in_both_modes()
    {
        var strict = new Dictionary<string, string> { ["Enabled"] = "true", ["Presets__0"] = "pii-vi" };
        await SqlAsync("CREATE TABLE khach (id int, SoDienThoai varchar(20), SoCCCD varchar(20)); INSERT INTO khach VALUES (1, '0912345678', '079204001234')", Off);
        await SqlAsync("CREATE VIEW khach_view AS SELECT id AS ma, notes AS DiaChiGiaoHang FROM people", Off);
        foreach (var masking in new[] { strict, BestEffort(strict) })
            Assert.Equal("""[[1,"******5678","***"]]""", (await SqlAsync("SELECT id, SoDienThoai, SoCCCD FROM khach", masking)).Rows());
        Assert.Equal("""[[1,"***"]]""", (await SqlAsync("SELECT * FROM khach_view", strict)).Rows());
        Assert.Equal("MASKING_VIOLATION", (await SqlAsync("SELECT id FROM khach WHERE SoCCCD LIKE '1%'", strict)).Code());
    }

    [Fact]
    public async Task Rules_are_by_table_and_a_hash_can_be_grouped()
    {
        var rule = Rule($"{Id}.{Schema}.people.notes", "hash");
        var first = (await SqlAsync("SELECT notes AS x FROM people", rule)).Rows();
        Assert.StartsWith("[[\"h:", first);
        Assert.Equal(first, (await SqlAsync("SELECT notes FROM people", rule)).Rows());
        Assert.Equal("""[["Lamp"]]""", (await SqlAsync("SELECT name AS notes FROM products", rule)).Rows());
    }

    [Fact]
    public async Task Exclude_is_never_masked_by_the_preset()
    {
        var masking = new Dictionary<string, string>(Pii) { ["Exclude__0__Match"] = $"{Id}.{Schema}.products.full_name" };
        Assert.Equal("""[["Desk lamp"]]""", (await SqlAsync("SELECT full_name FROM products", masking)).Rows());
        Assert.Equal("""[["J*******"]]""", (await SqlAsync("SELECT full_name FROM people", masking)).Rows());
    }

    [Fact]
    public async Task Search_marks_masked_columns_at_full_detail()
    {
        var table = (await CallAsync(ToolKind.SearchObjects, new { object_type = "table", pattern = "people", detail_level = "full" }, Pii)).Data().GetProperty("objects")[0];
        Assert.Equal(["email", "phone", "ssn", "full_name", "date_of_birth", "street_address", "ip_address", "card_number"],
            table.GetProperty("columns").EnumerateArray().Where(c => c.TryGetProperty("masked", out var m) && m.GetBoolean()).Select(c => c.GetProperty("name").GetString()));
        var column = await CallAsync(ToolKind.SearchObjects, new { object_type = "column", schema = Schema, table = "people", pattern = "ssn", detail_level = "full" }, Pii);
        Assert.True(column.Data().GetProperty("objects")[0].GetProperty("masked").GetBoolean());
        Assert.DoesNotContain("masked", (await CallAsync(ToolKind.SearchObjects, new { object_type = "table", detail_level = "full" }, Off)).GetRawText());
    }

    /// <summary>FR-10 AC: at most 10% more. Run by hand (it needs a quiet machine): --explicit only.</summary>
    [Theory(Explicit = true)]
    [InlineData("SELECT * FROM wide")]
    [InlineData("SELECT id, email FROM people")]
    public async Task Latency(string sql)
    {
        const int warmUp = 30, runs = 200;
        var configs = new[] { ("off", Config(Off)), ("best-effort", Config(BestEffort(Pii))), ("strict", Config(Pii)) };
        var times = configs.ToDictionary(c => c.Item1, _ => new List<double>());
        var random = new Random(1);
        for (var i = 0; i < warmUp + runs; i++)
        {
            random.Shuffle(configs);
            foreach (var (name, config) in configs)
            {
                // Otherwise the times are mostly about whose turn it is when memory is collected.
                GC.Collect();
                var watch = Stopwatch.StartNew();
                await CallAsync(ToolKind.ExecuteSql, new { sql }, config);
                if (i >= warmUp) times[name].Add(watch.Elapsed.TotalMilliseconds);
            }
        }
        foreach (var list in times.Values) list.Sort();
        foreach (var (name, list) in times)
            output.WriteLine($"{Id} {sql}, masking {name}: median {list[runs / 2]:0.00} ms ({(list[runs / 2] / times["off"][runs / 2] - 1) * 100:+0.0;-0.0}%), p95 {list[runs * 95 / 100]:0.00} ms");
    }
}
