using System.Text.Json.Nodes;
using Microsoft.ML.Tokenizers;

namespace MeowQuery.Protocol.Tests;

public sealed class ProcessTests(ITestOutputHelper output)
{
    private const string Secret = "S3cret-Value";
    // Port 1: nothing listens there.
    internal const string Unreachable = "sqlserver://sa:" + Secret + "@127.0.0.1:1/x";

    internal static JsonNode Result(string line) => JsonNode.Parse(line)!["result"] ?? throw new InvalidOperationException(line);

    private static async Task<string> ToolsAsync(ServerProcess server)
    {
        await server.AskAsync(ServerProcess.Initialize);
        await server.SendAsync(ServerProcess.Initialized);
        return Result(await server.AskAsync(ServerProcess.ListTools))["tools"]!.ToJsonString();
    }

    [Fact]
    public async Task The_tools_of_one_source_cost_at_most_400_tokens()
    {
        using var server = new ServerProcess(["--dsn", Unreachable, "--id", "dev_sql"]);
        var tokens = TiktokenTokenizer.CreateForEncoding("cl100k_base").CountTokens(await ToolsAsync(server));
        output.WriteLine($"{tokens} tokens");
        Assert.True(tokens <= 400, $"{tokens} tokens");
    }

    [Fact]
    public async Task Stdout_has_only_json_rpc_and_no_output_has_the_password()
    {
        using var server = new ServerProcess(["--dsn", Unreachable, "--log-level", "Trace"], ("MEOWQUERY__Defaults__ConnectionTimeout", "2"));
        var lines = new List<string> { await server.AskAsync(ServerProcess.Initialize) };
        await server.SendAsync(ServerProcess.Initialized);
        lines.Add(await server.AskAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"execute_sql","arguments":{"sql":"SELECT 'marker-in-sql'"}}}"""));
        lines.Add(await server.AskAsync("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"nope","arguments":{}}}"""));
        var (code, took, rest, stderr) = await server.CloseAsync();
        lines.AddRange(rest.Split('\n', StringSplitOptions.RemoveEmptyEntries));

        Assert.All(lines, l => Assert.Equal("2.0", (string?)JsonNode.Parse(l)!["jsonrpc"]));
        var call = Result(lines[1]);
        Assert.True((bool)call["isError"]!);
        Assert.Equal("SOURCE_UNAVAILABLE", (string?)JsonNode.Parse((string)Assert.Single(call["content"]!.AsArray())!["text"]!)!["code"]);
        Assert.Equal(-32602, (int)JsonNode.Parse(lines[2])!["error"]!["code"]!);
        Assert.Equal(0, code);
        Assert.True(took < TimeSpan.FromSeconds(1), took.ToString());
        Assert.Contains("sqlserver://sa:***@127.0.0.1:1/x", stderr);
        Assert.DoesNotContain(Secret, string.Concat(lines) + stderr);
        Assert.DoesNotContain("marker-in-sql", stderr);
    }

    [Theory]
    [InlineData(2, "--dsn", "postgres://u:" + Secret + "/x@h")]
    [InlineData(2, "--config", "no-such-file.json")]
    [InlineData(2, "--config", "a.json", "--dsn", "postgres://u@h")]
    [InlineData(2, "--nope")]
    [InlineData(2, "postgres://u:" + Secret + "@h")]
    [InlineData(2, "--dns=postgres://u:" + Secret + "@h")]
    [InlineData(2, "--readonly=" + Secret, "--dsn", "postgres://u@h")]
    [InlineData(2, "--dsn", "postgres://u@h", "--max-rows", "many")]
    [InlineData(2, "--id", "x")]
    [InlineData(2)]
    [InlineData(1, "--dsn", "postgres://u@h", "--validate")]
    public async Task Config_errors_and_validate_write_nothing_on_stdout(int expected, params string[] args)
    {
        using var server = new ServerProcess(args);
        var (code, _, stdout, stderr) = await server.CloseAsync();
        Assert.Equal(expected, code);
        Assert.Equal("", stdout);
        Assert.NotEqual("", stderr);
        Assert.DoesNotContain(Secret, stderr);
    }

    [Theory]
    [InlineData("Server=h;Bogus=1")]
    [InlineData("Server=h;Encrypt=maybe")]
    [InlineData("Server=h;Min Pool Size=20;Max Pool Size=5")]
    public async Task A_connection_string_the_driver_refuses_is_a_config_error(string raw)
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, $$"""{"Masking":{"Enabled":false},"Sources":[{"Id":"raw","Type":"sqlserver","ConnectionString":"{{raw}};User ID=u;Password={{Secret}}"}],"Tools":[{"Name":"execute_sql","Source":"raw"}]}""", TestContext.Current.CancellationToken);
            foreach (var args in new string[][] { ["--config", file, "--validate"], ["--config", file] })
            {
                using var server = new ServerProcess(args);
                var (code, _, stdout, stderr) = await server.CloseAsync();
                Assert.True(code == 2, $"{code}: {stderr}");
                Assert.Equal("", stdout);
                Assert.Contains("Source raw: ConnectionString", stderr);
                Assert.DoesNotContain(Secret, stderr);
            }
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Environment_variables_stand_in_for_flags()
    {
        using var server = new ServerProcess([], ("MEOWQUERY_DSN", Unreachable), ("MEOWQUERY_ID", "from_env"), ("MEOWQUERY_READONLY", "true"));
        Assert.Contains("Execute read-only SQL on the from_env (sqlserver) database.", await ToolsAsync(server));
    }

    [Fact]
    public async Task An_empty_readonly_variable_is_refused()
    {
        using var server = new ServerProcess(["--dsn", Unreachable], ("MEOWQUERY_READONLY", ""));
        Assert.Equal(2, (await server.CloseAsync()).Code);
    }

    [Fact]
    public async Task Masking_refuses_to_start_until_it_is_built()
    {
        using var server = new ServerProcess(["--dsn", Unreachable], ("MEOWQUERY__Masking__Enabled", "true"));
        var (code, _, _, stderr) = await server.CloseAsync();
        Assert.Equal(2, code);
        Assert.Contains("NOT be masked", stderr);
    }

    [Fact]
    public async Task Help_lists_every_flag_and_version_is_printed()
    {
        using var help = new ServerProcess(["--help"]);
        var text = (await help.CloseAsync()).Stdout;
        Assert.All(["--config", "--dsn", "--id", "--readonly", "--max-rows", "--query-timeout", "--demo", "--validate", "--log-level", "--version", "-v"],
            flag => Assert.Contains(flag, text));
        using var version = new ServerProcess(["-v"]);
        Assert.Matches(@"^\d+\.\d+\.\d+", (await version.CloseAsync()).Stdout);
    }
}
