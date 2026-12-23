using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MeowQuery.Protocol.Tests;

/// <summary>FR-11 on the real process.</summary>
public sealed class AuditTests
{
    private const string Dsn = "postgres://u:S3cret-Value@127.0.0.1:1/x";

    private static string Call(int id, string tool, string arguments, string meta = "") =>
        $$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}}{{{meta}}}}}""";

    private static JsonNode[] Events(ServerProcess server) => [.. server.Audit().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!)];

    private static async Task<ServerProcess> StartAsync(string[] args, params (string, string)[] env)
    {
        var server = new ServerProcess(["--dsn", Dsn, .. args], [("MEOWQUERY__Defaults__ConnectionTimeout", "2"), .. env]);
        await server.AskAsync(ServerProcess.Initialize);
        await server.SendAsync(ServerProcess.Initialized);
        return server;
    }

    [Fact]
    public async Task Each_call_is_one_event()
    {
        using var server = await StartAsync(["--readonly"]);
        await server.AskAsync(Call(11, "execute_sql", """{"sql":"SELECT 'S3cret-Value'"}""", ""","_meta":{"meowhub/client":"claude-code"}"""));
        await server.AskAsync(Call(12, "execute_sql", """{"sql":"DELETE FROM t"}"""));
        await server.AskAsync(Call(13, "explain_sql", """{"sql":"SELECT 1","analyze":true}"""));
        await server.AskAsync(Call(14, "execute_sql", """{"sql":5}""", ""","_meta":{"meowhub/client":{"a":1}}"""));
        await server.AskAsync(Call(15, "nope", "{}"));
        var (code, took, _, stderr) = await server.CloseAsync();
        Assert.Equal(0, code);
        Assert.True(took < TimeSpan.FromSeconds(1), took.ToString());
        var events = Events(server);
        Assert.Equal(["startup", "tool_call", "tool_call", "tool_call", "tool_call", "tool_call", "shutdown"], events.Select(e => (string)e["eventType"]!));
        var calls = events[1..6];
        Assert.Equal(["11", "12", "13", "14", "15"], calls.Select(c => (string)c["correlationId"]!));
        Assert.Equal(["error:SOURCE_UNAVAILABLE", "blocked:READONLY_VIOLATION", "blocked:READONLY_VIOLATION", "error:VALIDATION_ERROR", "error:VALIDATION_ERROR"], calls.Select(c => (string)c["outcome"]!));
        Assert.Equal(["claude-code", null, null, null, null], calls.Select(c => (string?)c["endClient"]));
        Assert.Equal([null, null, true, null, null], calls.Select(c => (bool?)c["analyze"]));
        Assert.Equal("test", (string?)calls[0]["clientInfo"]!["name"]);
        Assert.Equal("pg:u", (string?)calls[0]["dbPrincipal"]);
        Assert.DoesNotContain("S3cret-Value", server.Audit());
        Assert.DoesNotContain("DELETE FROM", stderr);
    }

    /// <summary>The event is written behind the answer, so a kill may still cost the one being written (FR-11.3). It never waits for a
    /// stop or for more events.</summary>
    [Fact]
    public async Task An_event_is_written_without_a_stop_and_survives_a_kill()
    {
        using var server = await StartAsync(["--readonly"]);
        await server.AskAsync(Call(21, "execute_sql", """{"sql":"DELETE FROM t"}"""));
        for (var watch = Stopwatch.StartNew(); !server.Audit().Contains("\"correlationId\":\"21\"") && watch.Elapsed < TimeSpan.FromSeconds(10);) await Task.Delay(10);
        server.Process.Kill();
        await server.Process.WaitForExitAsync();
        Assert.Contains("\"correlationId\":\"21\"", server.Audit());
        Assert.DoesNotContain("shutdown", server.Audit());
    }

    [Fact]
    public async Task A_directory_that_cannot_be_written_stops_no_call()
    {
        var file = Path.GetTempFileName();
        try
        {
            using var server = await StartAsync(["--readonly"], ("MEOWQUERY__Audit__Directory", Path.Combine(file, "audit")));
            Assert.Contains("READONLY_VIOLATION", await server.AskAsync(Call(31, "execute_sql", """{"sql":"DELETE FROM t"}""")));
            var (code, _, _, stderr) = await server.CloseAsync();
            Assert.Equal(0, code);
            Assert.Contains("The audit log can't be written", stderr);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task A_wrong_config_is_recorded_where_the_audit_log_is_known()
    {
        using var server = new ServerProcess(["--dsn", Dsn], ("MEOWQUERY__Defaults__MaxRows", "-5"));
        Assert.Equal(2, (await server.CloseAsync()).Code);
        var only = Assert.Single(Events(server));
        Assert.Equal("config_error", (string?)only["eventType"]);
        Assert.Contains("MaxRows", only["errors"]!.ToJsonString());

        using var validate = new ServerProcess(["--dsn", Dsn, "--validate"], ("MEOWQUERY__Defaults__MaxRows", "-5"));
        Assert.Equal(2, (await validate.CloseAsync()).Code);
        Assert.Empty(validate.Audit());

        using var off = new ServerProcess(["--dsn", Dsn], ("MEOWQUERY__Defaults__MaxRows", "-5"), ("MEOWQUERY__Audit__Enabled", "false"));
        Assert.Equal(2, (await off.CloseAsync()).Code);
        Assert.Empty(off.Audit());
    }
}
