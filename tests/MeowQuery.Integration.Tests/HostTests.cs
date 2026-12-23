using System.Diagnostics;
using System.Text.Json;
using MeowQuery.Protocol.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MeowQuery.Integration.Tests;

/// <summary>MeowQuery hosted as MeowHub's StdioProcessHost does it (PRD §10): a process of its own, the SDK's client over its pipes,
/// a time limit per call, and on stop: stdin closed, 2 s, then killed.</summary>
public abstract class HostTests(PostgresFixture postgres, ITestOutputHelper output)
{
    protected PostgresFixture Postgres { get; } = postgres;

    protected const string SecretName = "MEOWHOST_DB_PASSWORD";
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(2);

    protected async Task HostAsync(string dsn, string password, string slow, Func<Task<int>> running)
    {
        const string query = "SELECT name FROM t WHERE id = 1";
        var config = Path.Combine(Postgres.Folder, Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new { Masking = new { Enabled = false }, Sources = new[] { new { Id = "dev", Description = "Test", Dsn = dsn } } }));
        var seen = new List<string>();
        var definitions = new List<string>();
        for (var start = 0; start < 2; start++)
        {
            // MeowHub's log level is not set; the most talkative one is the hardest test for the password.
            using var server = new ServerProcess(["--config", config, "--log-level", "Trace"], (SecretName, password));
            var input = server.Process.StandardInput.BaseStream;
            await using (var client = await McpClient.CreateAsync(new StreamClientTransport(input, server.Process.StandardOutput.BaseStream),
                new McpClientOptions { ClientInfo = new Implementation { Name = "MeowHub", Version = "1.0.0" } }))
            {
                var tools = await client.ListToolsAsync();
                definitions.Add(JsonSerializer.Serialize(tools.Select(t => t.ProtocolTool)));
                Assert.Equal(["execute_sql", "search_objects", "explain_sql"], tools.Select(t => t.Name));

                Assert.Contains("một", await CallAsync("execute_sql", new() { ["sql"] = query }));
                Assert.Contains("\"name\":\"t\"", await CallAsync("search_objects", new() { ["object_type"] = "table", ["detail_level"] = "full" }));
                Assert.Contains("EXECUTION_ERROR", await CallAsync("execute_sql", new() { ["sql"] = "SELECT * FROM nope" }, isError: true));

                if (start == 0)
                {
                    using var limit = new CancellationTokenSource(CallTimeout);
                    var watch = Stopwatch.StartNew();
                    var call = client.CallToolAsync("execute_sql", new Dictionary<string, object?> { ["sql"] = slow }, cancellationToken: limit.Token).AsTask();
                    await SqlServerExecuteTests.UntilAsync(async () => await running() == 1);
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
                    var gaveUp = watch.Elapsed;
                    await SqlServerExecuteTests.UntilAsync(async () => await running() == 0);
                    output.WriteLine($"the host gave up after {gaveUp.TotalSeconds:0.0} s, the query was gone {(watch.Elapsed - gaveUp).TotalMilliseconds:0} ms later");
                    Assert.Contains("một", await CallAsync("execute_sql", new() { ["sql"] = query }));
                }

                async Task<string> CallAsync(string name, Dictionary<string, object?> arguments, bool isError = false)
                {
                    using var limit = new CancellationTokenSource(CallTimeout);
                    var result = await client.CallToolAsync(name, arguments, cancellationToken: limit.Token);
                    var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));
                    seen.Add(JsonSerializer.Serialize(result));
                    Assert.True(isError == (result.IsError ?? false), text);
                    return text;
                }
            }
            var (code, took, stdout, stderr) = await server.CloseAsync();
            Assert.Equal(0, code);
            Assert.True(took < StopGrace, $"stopped after {took}");
            var audit = server.Audit();
            // Three calls, and on the first start the one that was given up and the one after it.
            Assert.Equal(start == 0 ? 5 : 3, audit.Split('\n').Count(l => l.Contains("\"eventType\":\"tool_call\"")));
            Assert.Contains("\"clientInfo\":{\"name\":\"MeowHub\",\"version\":\"1.0.0\"}", audit);
            seen.AddRange([stdout, stderr, audit]);
        }
        await MaskedAsync(config, password, query);
        Assert.Equal(definitions[0], definitions[1]);
        Assert.NotEmpty(string.Concat(seen));
        Assert.All(seen.Concat(definitions), text => Assert.DoesNotContain(password, text));
    }

    /// <summary>FR-10 AC: a masked value is in no result, log or audit event.</summary>
    private static async Task MaskedAsync(string config, string password, string query)
    {
        using var server = new ServerProcess(["--config", config, "--log-level", "Trace"], (SecretName, password),
            ("MEOWQUERY__Masking__Enabled", "true"), ("MEOWQUERY__Masking__Rules__0__Match", "dev.*.t.name"), ("MEOWQUERY__Masking__Rules__0__Strategy", "full"));
        await server.AskAsync(ServerProcess.Initialize);
        await server.SendAsync(ServerProcess.Initialized);
        var answer = await server.AskAsync($$$$"""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"execute_sql","arguments":{"sql":"{{{{query}}}}"}}}""");
        var (_, _, stdout, stderr) = await server.CloseAsync();
        var audit = server.Audit();
        Assert.Matches("""maskedColumns":\["(dbo|public|main)\.t\.name"\]""", audit);
        // The SDK escapes what isn't ASCII, so the letters around it count too.
        Assert.Matches(@"rows\\?.*\*\*\*", answer);
        Assert.All([answer, stdout, stderr, audit], text => { Assert.DoesNotContain("một", text); Assert.DoesNotContain("u1ED9", text, StringComparison.OrdinalIgnoreCase); });
    }
}

public sealed class SqlServerHostTests(SqlServerFixture server, PostgresFixture postgres, ITestOutputHelper output) : HostTests(postgres, output)
{
    [Fact]
    public async Task Works_hosted()
    {
        var db = await server.CreateAsync();
        var b = new SqlConnectionStringBuilder(db.ConnectionString);
        var dsn = $"sqlserver://{b.UserID}:${{{SecretName}}}@{b.DataSource.Replace("tcp:", "").Replace(',', ':')}/{b.InitialCatalog}?trustServerCertificate=true";
        await HostAsync(dsn, b.Password, "WAITFOR DELAY '00:01:00'",
            () => db.ScalarAsync<int>("SELECT COUNT(*) FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND session_id <> @@SPID AND command = 'WAITFOR'"));
    }
}

public sealed class PostgresHostTests(PostgresFixture server, ITestOutputHelper output) : HostTests(server, output)
{
    [Fact]
    public async Task Works_hosted()
    {
        var db = await Postgres.CreateAsync(17);
        var s = db.Settings;
        await HostAsync($"postgres://{s.Username}:${{{SecretName}}}@{s.Host}:{s.Port}/{s.Database}?sslmode=require", s.Password!, "SELECT pg_sleep(60)",
            async () => (int)await db.ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND state = 'active' AND query = 'SELECT pg_sleep(60)'"));
    }
}

public sealed class SqliteHostTests(PostgresFixture postgres, ITestOutputHelper output) : HostTests(postgres, output)
{
    [Fact]
    public async Task Works_hosted()
    {
        using var db = new SqliteDatabase();
        // It has no password. The one given is only looked for in what comes out.
        await HostAsync($"sqlite:///{db.Path.Replace('\\', '/')}", Guid.NewGuid().ToString("N"),
            "UPDATE t SET v = v WHERE (WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT count(*) FROM c) > 0", () => Task.FromResult(Locked(db.Path) ? 1 : 0));
    }

    /// <summary>A write holds the database's one write lock from its start to its end.</summary>
    private static bool Locked(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 1 }.ConnectionString);
        connection.Open();
        // The command would wait for the lock, a second at least.
        SQLitePCL.raw.sqlite3_exec(connection.Handle!, "BEGIN IMMEDIATE");
        return SQLitePCL.raw.sqlite3_get_autocommit(connection.Handle!) != 0;
    }
}
