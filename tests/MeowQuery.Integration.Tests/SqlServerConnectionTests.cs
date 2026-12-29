using System.Diagnostics;
using System.Text.Json.Nodes;
using MeowQuery.Connectors.SqlServer;
using MeowQuery.Core.Configuration;
using MeowQuery.Protocol.Tests;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace MeowQuery.Integration.Tests;

public sealed class SqlServerConnectionTests(SqlServerFixture server)
{
    private const string Wrong = "Wr0ng-Password-Value";

    private static SqlConnectionStringBuilder Built(string dsn, params (string, string)[] env)
    {
        var config = ConfigLoader.Load(new ConfigInput(env.ToDictionary(e => e.Item1, e => e.Item2), Dsn: dsn)).Config!;
        return new SqlConnectionStringBuilder(SqlServerConnector.ConnectionString(config.Sources[0], config.Defaults));
    }

    [Fact]
    public void Settings_reach_the_driver()
    {
        var b = Built("sqlserver://u:${P}@h:1444/db?encrypt=false&trustServerCertificate=true&instanceName=X&applicationIntent=ReadOnly", ("P", "a;b='c"));
        Assert.Equal(("h,1444", "db", "u", "a;b='c", true, ApplicationIntent.ReadOnly), (b.DataSource, b.InitialCatalog, b.UserID, b.Password, b.TrustServerCertificate, b.ApplicationIntent));
        Assert.Equal((SqlConnectionEncryptOption.Optional, 15, 10, "MeowQuery"), (b.Encrypt, b.ConnectTimeout, b.MaxPoolSize, b.ApplicationName));
        Assert.Equal(@"h\X", Built("sqlserver://u:p@h?instanceName=X").DataSource);
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, Built("sqlserver://u:p@h").Encrypt);
    }

    [Fact]
    public async Task A_wrong_password_and_a_closed_port_are_SOURCE_UNAVAILABLE()
    {
        foreach (var change in new Action<SqlConnectionStringBuilder>[] { b => b.Password = Wrong, b => b.DataSource = "127.0.0.1,1" })
        {
            var b = new SqlConnectionStringBuilder(server.AdminConnectionString) { InitialCatalog = "master" };
            change(b);
            var answer = await new TestDatabase(b.ConnectionString).SqlAsync("SELECT 1");
            Assert.Equal("SOURCE_UNAVAILABLE", answer.Code());
            Assert.Contains("source 'dev' (sqlserver://", answer.Error());
            Assert.DoesNotContain(b.Password, answer.GetRawText());
        }
    }

    [Fact]
    public async Task A_source_that_comes_back_works_again()
    {
        await using var container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").WithPassword("Mq-" + Guid.NewGuid().ToString("N") + "-A1").WithPortBinding(FreePort(), 1433).Build();
        await container.StartAsync();
        var db = new TestDatabase(new SqlConnectionStringBuilder(container.GetConnectionString()) { InitialCatalog = "master" }.ConnectionString);
        Assert.Equal("[[1]]", (await db.SqlAsync("SELECT 1")).Rows());
        await container.StopAsync();
        Assert.Equal("SOURCE_UNAVAILABLE", (await db.SqlAsync("SELECT 1")).Code());
        await container.StartAsync();
        Assert.Equal("[[1]]", (await db.SqlAsync("SELECT 1")).Rows());
    }

    /// <summary>SqlClient's pool would repeat the last error for 5 s and more without trying.</summary>
    [Fact]
    public async Task The_call_after_a_failure_tries_again_at_once()
    {
        var password = "Rd-" + Guid.NewGuid().ToString("N") + "-A1";
        var login = "mq_l_" + Guid.NewGuid().ToString("N");
        var db = new TestDatabase(new SqlConnectionStringBuilder(server.AdminConnectionString) { InitialCatalog = "master", UserID = login, Password = password }.ConnectionString);
        Assert.Equal("SOURCE_UNAVAILABLE", (await db.SqlAsync("SELECT 1")).Code());
        await server.CreateLoginAsync(login, password);
        Assert.Equal("[[1]]", (await db.SqlAsync("SELECT 1")).Rows());
    }

    [Fact]
    public async Task Validate_says_when_the_login_may_write()
    {
        var db = await server.CreateAsync();
        var password = "Rd-" + Guid.NewGuid().ToString("N") + "-A1";
        var login = "l_" + Guid.NewGuid().ToString("N");
        await server.CreateLoginAsync(login, password);
        await SqlServerFixture.RunAsync(db.ConnectionString, $"CREATE USER {login} FOR LOGIN {login}", $"ALTER ROLE db_datareader ADD MEMBER {login}", "CREATE SCHEMA other");
        var b = new SqlConnectionStringBuilder(db.ConnectionString) { UserID = login, Password = password };
        var config = new TestDatabase(b.ConnectionString).Config(readOnly: true);
        var connector = new SqlServerConnector(config.Sources[0], config.Defaults);

        Assert.Null(await connector.WritableAsync(default));
        Assert.DoesNotContain("warning", await ValidateAsync("--readonly"));
        await SqlServerFixture.RunAsync(db.ConnectionString, $"GRANT UPDATE ON dbo.t TO {login}");
        Assert.Equal("at least one table", await connector.WritableAsync(default));
        await SqlServerFixture.RunAsync(db.ConnectionString, $"GRANT INSERT ON SCHEMA::other TO {login}");
        Assert.Equal("at least one schema", await connector.WritableAsync(default));
        await SqlServerFixture.RunAsync(db.ConnectionString, $"ALTER ROLE db_datawriter ADD MEMBER {login}");
        Assert.Equal("the whole database", await connector.WritableAsync(default));
        Assert.Contains("the login may write to the whole database", await ValidateAsync("--readonly"));
        // Tools that may write are meant to.
        Assert.DoesNotContain("warning", await ValidateAsync());

        async Task<string> ValidateAsync(params string[] args)
        {
            var dsn = $"sqlserver://{login}:${{SQL_PASSWORD}}@{b.DataSource.Replace("tcp:", "").Replace(',', ':')}/{b.InitialCatalog}?trustServerCertificate=true";
            using var process = new ServerProcess(["--dsn", dsn, "--validate", .. args], ("SQL_PASSWORD", password));
            var (code, _, _, stderr) = await process.CloseAsync();
            Assert.True(code == 0 && stderr.Contains("default: connected"), stderr);
            return stderr;
        }
    }

    /// <summary>Below the range that Windows, Linux and Docker give ports from: otherwise another container may take the port
    /// while the test has its own stopped.</summary>
    internal static int FreePort()
    {
        while (true)
        {
            var port = Random.Shared.Next(20_000, 30_000);
            using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
            try
            {
                listener.Start();
                return port;
            }
            catch (System.Net.Sockets.SocketException) { }
        }
    }

    /// <summary>The built program over stdio, as a host runs it.</summary>
    [Fact]
    public async Task The_program_answers_and_stops_during_a_query()
    {
        var db = await server.CreateAsync();
        var b = new SqlConnectionStringBuilder(db.ConnectionString);
        var dsn = $"sqlserver://{b.UserID}:${{SQL_PASSWORD}}@{b.DataSource.Replace("tcp:", "").Replace(',', ':')}/{b.InitialCatalog}?trustServerCertificate=true";
        using (var process = new ServerProcess(["--dsn", dsn, "--log-level", "Trace"], ("SQL_PASSWORD", b.Password)))
        {
            await process.AskAsync(ServerProcess.Initialize);
            await process.SendAsync(ServerProcess.Initialized);
            var first = await process.AskAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"execute_sql","arguments":{"sql":"SELECT name FROM t WHERE id = 1"}}}""");
            Assert.Contains("một", (string?)JsonNode.Parse(first)!["result"]!["content"]![0]!["text"]);
            await process.SendAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"execute_sql","arguments":{"sql":"WAITFOR DELAY '00:00:30'"}}}""");
            await process.Process.StandardInput.FlushAsync();
            var running = $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND session_id <> @@SPID";
            await SqlServerExecuteTests.UntilAsync(async () => await db.ScalarAsync<int>(running) == 1);
            var (code, took, stdout, stderr) = await process.CloseAsync();
            Assert.Equal(0, code);
            Assert.True(took < TimeSpan.FromSeconds(1), took.ToString());
            Assert.DoesNotContain(b.Password, first + stdout + stderr);
            Assert.DoesNotContain("SELECT name", stderr);
            await SqlServerExecuteTests.UntilAsync(async () => await db.ScalarAsync<int>(running) == 0);
        }

        using var good = new ServerProcess(["--dsn", dsn, "--validate"], ("SQL_PASSWORD", b.Password));
        var ok = await good.CloseAsync();
        Assert.True(ok.Code == 0 && ok.Stderr.Contains("default: connected"), ok.Stderr);
        using var bad = new ServerProcess(["--dsn", dsn, "--validate"], ("SQL_PASSWORD", Wrong));
        var failed = await bad.CloseAsync();
        Assert.Equal((1, ""), (failed.Code, failed.Stdout));
        Assert.Contains("Login failed", failed.Stderr);
        Assert.DoesNotContain(Wrong, failed.Stderr);
    }
}
