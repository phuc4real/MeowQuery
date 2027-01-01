using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MeowQuery.Core.Auditing;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Tools;

namespace MeowQuery.Core.Tests;

public sealed class AuditTests(ITestOutputHelper output) : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly DateTimeOffset Noon = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "meowquery-audit-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _warnings = [];

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private AuditFile Files(long maxBytes = 1_000, int retained = 10, AuditRolling rolling = AuditRolling.Day, Func<DateTimeOffset>? clock = null) =>
        new(_directory, rolling, maxBytes, retained, clock ?? (() => Noon));

    private string[] Names() => [.. Directory.GetFiles(_directory).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    private string Read(string name) => File.ReadAllText(Path.Combine(_directory, name));

    private static readonly SourceConfig Source = ConfigLoader.Load(new ConfigInput(new Dictionary<string, string>(), Dsn: "sqlserver://app_reader:S3cret-Value@h/db", Id: "dev_sql")).Config!.Sources[0];

    private static ToolDefinition Tool(ToolKind kind = ToolKind.ExecuteSql, bool readOnly = false) => new(ToolRegistry.BaseName(kind), kind, "", default, new ToolHints(readOnly, null, null), Source, readOnly, 400);

    private static AuditedCall Call(string? sql = "SELECT 1", string? code = null, CallStats? stats = null, ToolDefinition? tool = null, string? endClient = null, string? callId = null) =>
        new(Noon, TimeSpan.FromMilliseconds(42.7), "17", "MeowHub", "0.2.0", endClient, callId, tool?.Name ?? "nope", tool, sql, null, code, stats);

    private AuditLogger Logger(AuditSqlText text = AuditSqlText.Full, string? directory = null, int capacity = 10_000) =>
        AuditLogger.For(new AuditConfig(true, directory ?? _directory, AuditRolling.None, 100, 30, text), "1.0.0", new Redactor([Source]), w => { lock (_warnings) _warnings.Add(w); }, capacity)!;

    private async Task<JsonElement[]> EventsAsync(AuditLogger logger)
    {
        await logger.CompleteAsync(Limit);
        return [.. Read("meowquery-audit.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement)];
    }

    [Fact]
    public void Rolls_by_day_and_goes_on_with_the_days_file()
    {
        var now = Noon;
        using (var files = Files(clock: () => now))
        {
            files.Append("1\n"u8);
            now += TimeSpan.FromHours(11);
            files.Append("2\n"u8);
            now += TimeSpan.FromHours(1);
            files.Append("3\n"u8);
        }
        using (var files = Files(clock: () => now)) files.Append("4\n"u8);
        Assert.Equal(["meowquery-audit-2026-12-21.jsonl", "meowquery-audit-2026-12-22.jsonl"], Names());
        Assert.Equal(("1\n2\n", "3\n4\n"), (Read(Names()[0]), Read(Names()[1])));
    }

    [Fact]
    public void Rolls_by_size_and_deletes_the_oldest_files_only()
    {
        Directory.CreateDirectory(_directory);
        foreach (var other in new[] { "notes.jsonl", "meowquery-audit-mine.jsonl" }) File.WriteAllText(Path.Combine(_directory, other), "x");
        File.WriteAllText(Path.Combine(_directory, "meowquery-audit-2025-01-01.jsonl"), "old");
        File.SetLastWriteTimeUtc(Path.Combine(_directory, "meowquery-audit-2025-01-01.jsonl"), new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        using (var files = Files(maxBytes: 10, retained: 3))
        {
            files.Append("12345\n"u8);
            files.Append("abc\n"u8);
            files.Append("a line longer than a file may be\n"u8);
            Assert.Contains("meowquery-audit-2025-01-01.jsonl", Names());
            files.Append("x\n"u8);
        }
        Assert.Equal(["meowquery-audit-2026-12-21.1.jsonl", "meowquery-audit-2026-12-21.2.jsonl", "meowquery-audit-2026-12-21.jsonl", "meowquery-audit-mine.jsonl", "notes.jsonl"], Names());
        Assert.Equal("12345\nabc\n", Read("meowquery-audit-2026-12-21.jsonl"));
    }

    [Fact]
    public void Two_processes_write_to_a_file_each_and_neither_deletes_the_others()
    {
        using var first = Files(retained: 1, rolling: AuditRolling.None);
        using var second = Files(retained: 1, rolling: AuditRolling.None);
        first.Append("1\n"u8);
        second.Append("2\n"u8);
        first.Append("3\n"u8);
        first.Dispose();
        second.Dispose();
        Assert.Equal(("1\n3\n", "2\n"), (Read("meowquery-audit.jsonl"), Read("meowquery-audit.1.jsonl")));
    }

    [Fact]
    public void Half_a_line_of_a_killed_process_does_not_spoil_the_next()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "meowquery-audit.jsonl"), "{\"half");
        using (var files = Files(rolling: AuditRolling.None)) files.Append("{}\n"u8);
        Assert.Equal("{\"half\n{}\n", Read("meowquery-audit.jsonl"));
    }

    [Fact]
    public async Task An_event_has_the_fields_of_the_requirements()
    {
        var logger = Logger();
        logger.ToolCall(Call("SELECT 'một', 'S3cret-Value'", null, new CallStats(1, null, true, ["dbo.Customers.Email"]), Tool(), new string('c', 150), "toolu_01K2Y4WT8LXCepwj22JxUYzb"));
        var line = (await EventsAsync(logger))[0].GetRawText();
        var json = JsonDocument.Parse(line).RootElement;
        Assert.Equal(["timestamp", "eventId", "eventType", "principal", "correlationId", "dbPrincipal", "clientInfo", "endClient", "callId", "tool", "source", "readOnly", "analyze",
            "statementHash", "sqlText", "outcome", "rowsReturned", "rowsAffected", "truncated", "maskedColumns", "durationMs", "serverVersion"], json.EnumerateObject().Select(p => p.Name));
        Assert.StartsWith("""{"timestamp":"2026-12-21T12:00:00.000Z",""", line);
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("SELECT 'một', 'S3cret-Value'")));
        Assert.EndsWith($$"""
            "correlationId":"17","dbPrincipal":"sql:app_reader","clientInfo":{"name":"MeowHub","version":"0.2.0"},"endClient":"{{new string('c', 100)}}","callId":"toolu_01K2Y4WT8LXCepwj22JxUYzb","tool":"execute_sql","source":"dev_sql","readOnly":false,"analyze":null,"statementHash":"sha256:{{hash}}","sqlText":"SELECT 'một', '***'","outcome":"success","rowsReturned":1,"rowsAffected":null,"truncated":true,"maskedColumns":["dbo.Customers.Email"],"durationMs":42,"serverVersion":"1.0.0"}
            """, line);
        Assert.StartsWith("os:", json.GetProperty("principal").GetString());
    }

    [Fact]
    public async Task Values_in_the_sql_are_left_out()
    {
        const string sql = "SELECT id FROM [Khách 1] -- for 079204001234\nWHERE cccd = N'079204001234' AND phone = 0912345678";
        var logger = Logger(AuditSqlText.RedactLiterals);
        logger.ToolCall(Call(sql, tool: Tool()));
        logger.ToolCall(Call("SELECT 'an open quote", code: ErrorCodes.Validation, tool: Tool()));
        logger.ToolCall(Call("SELECT 'no such tool'", code: ErrorCodes.Validation));
        var events = await EventsAsync(logger);
        Assert.Equal(["SELECT id FROM [Khách 1] WHERE cccd = N'?' AND phone = ?", null, null], events.Select(e => e.GetProperty("sqlText").GetString()));
        Assert.Equal("sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sql))), events[0].GetProperty("statementHash").GetString());
        Assert.All(events, e => Assert.StartsWith("sha256:", e.GetProperty("statementHash").GetString()));
    }

    [Fact]
    public async Task Every_outcome_is_one_line()
    {
        var logger = Logger(AuditSqlText.HashOnly);
        logger.Startup([Source]);
        logger.ToolCall(Call("a\nb\ud800\u2028", tool: Tool()));
        logger.ToolCall(Call(code: ErrorCodes.ReadOnlyViolation, tool: Tool(readOnly: true)));
        logger.ToolCall(Call(code: ErrorCodes.MaskingViolation, tool: Tool()));
        logger.ToolCall(Call(code: ErrorCodes.Execution, tool: Tool()));
        logger.ToolCall(Call(sql: null, code: ErrorCodes.Validation));
        logger.ConfigError(["Sources:0:Id: is required"]);
        logger.Shutdown();
        var events = await EventsAsync(logger);
        Assert.Equal(["startup", "tool_call", "tool_call", "tool_call", "tool_call", "tool_call", "config_error", "shutdown"], events.Select(e => e.GetProperty("eventType").GetString()));
        Assert.Equal("""[{"id":"dev_sql","engine":"sqlserver","authentication":"sql","dbPrincipal":"sql:app_reader"}]""", events[0].GetProperty("sources").GetRawText());
        Assert.Equal(["success", "blocked:READONLY_VIOLATION", "blocked:MASKING_VIOLATION", "error:EXECUTION_ERROR", "error:VALIDATION_ERROR"], events[1..6].Select(e => e.GetProperty("outcome").GetString()));
        Assert.All(events[1..6], e => Assert.Equal(JsonValueKind.Null, e.GetProperty("sqlText").ValueKind));
        Assert.StartsWith("sha256:", events[1].GetProperty("statementHash").GetString());
        Assert.Equal(JsonValueKind.Null, events[5].GetProperty("source").ValueKind);
        Assert.Equal(8, events.Select(e => e.GetProperty("eventId").GetString()).Distinct().Count());
        Assert.Empty(_warnings);
    }

    public static TheoryData<string?, bool> CallIds => new()
    {
        { "toolu_01K2Y4WT8LXCepwj22JxUYzb", true }, { "a", true }, { "-_9Z", true }, { new string('x', 128), true },
        { null, false }, { "", false }, { new string('x', 129), false }, { "a b", false }, { "a.b", false }, { "a\n", false }, { "é", false }, { "\u0663", false }, { "\ud800", false },
    };

    [Theory]
    [MemberData(nameof(CallIds), DisableDiscoveryEnumeration = true)]
    public async Task A_call_id_is_logged_whole_or_not_at_all(string? id, bool logged)
    {
        var logger = Logger();
        string?[] codes = [null, ErrorCodes.Execution, ErrorCodes.ReadOnlyViolation];
        foreach (var code in codes) logger.ToolCall(Call(code: code, tool: Tool(), callId: id));
        var events = await EventsAsync(logger);
        Assert.Equal(["success", "error:EXECUTION_ERROR", "blocked:READONLY_VIOLATION"], events.Select(e => e.GetProperty("outcome").GetString()));
        Assert.All(events, e => Assert.Equal(logged ? id : null, e.GetProperty("callId").GetString()));
        Assert.Empty(_warnings);
    }

    [Theory]
    [InlineData("Server=h;User ID=bob;Password=S3cret-Value", "sql:bob")]
    [InlineData("Server=h;uid=bob;pwd=S3cret-Value", "sql:bob")]
    [InlineData("Server=h;Integrated Security=true", "integrated:")]
    [InlineData("Server=h;Authentication=Active Directory Service Principal;User ID=app-id;Password=S3cret-Value", "entra")]
    public async Task The_account_of_a_connection_string_is_named(string text, string principal)
    {
        var logger = Logger();
        logger.Startup([new SourceConfig { Id = "x", Engine = DbEngine.SqlServer, ConnectionString = text }]);
        var line = (await EventsAsync(logger))[0].GetRawText();
        Assert.Contains($"\"dbPrincipal\":\"{principal}", line);
        Assert.DoesNotContain("S3cret-Value", line);
    }

    [Fact]
    public async Task A_directory_that_cannot_be_written_costs_the_events_and_one_warning()
    {
        Directory.CreateDirectory(_directory);
        var file = Path.Combine(_directory, "a-file");
        File.WriteAllText(file, "");
        var logger = Logger(directory: Path.Combine(file, "audit"));
        for (var i = 0; i < 5; i++) logger.ToolCall(Call(tool: Tool()));
        await logger.CompleteAsync(Limit);
        Assert.Equal(5, logger.Dropped);
        Assert.Contains("can't be written", Assert.Single(_warnings));
    }

    [Fact]
    public async Task What_a_full_queue_refuses_is_counted()
    {
        var logger = Logger(capacity: 1);
        for (var i = 0; i < 5_000; i++) logger.ToolCall(Call(tool: Tool()));
        var written = (await EventsAsync(logger)).Length;
        Assert.True(logger.Dropped > 0);
        Assert.Equal(5_000, written + logger.Dropped);
        Assert.Contains("queue is full", Assert.Single(_warnings));
    }

    [Fact]
    public void Off_is_no_logger() => Assert.Null(AuditLogger.For(new AuditConfig(false, _directory, AuditRolling.Day, 1, 1, AuditSqlText.Full), "1", new Redactor([]), _ => { }));

    /// <summary>FR-11 AC: at most 2 ms p95 per call. Both what the call waits for and until the event is written.</summary>
    [Fact]
    public async Task Costs_a_call_next_to_nothing()
    {
        var waits = new List<double>();
        var logger = Logger();
        var sql = "SELECT " + new string('x', 2_000);
        for (var i = 0; i < 1_000; i++)
        {
            var watch = Stopwatch.StartNew();
            logger.ToolCall(Call(sql, tool: Tool()));
            waits.Add(watch.Elapsed.TotalMilliseconds);
        }
        await logger.CompleteAsync(Limit);
        using var files = Files(maxBytes: 100_000_000);
        var line = Encoding.UTF8.GetBytes(sql + "\n");
        var writes = new List<double>();
        for (var i = 0; i < 1_000; i++)
        {
            var watch = Stopwatch.StartNew();
            files.Append(line);
            writes.Add(watch.Elapsed.TotalMilliseconds);
        }
        output.WriteLine($"p95: the call waits {P95(waits):0.0000} ms, the write takes {P95(writes):0.0000} ms");
        Assert.True(P95(waits) <= 2);

        static double P95(List<double> times) => times.Order().ElementAt(times.Count * 95 / 100);
    }
}
