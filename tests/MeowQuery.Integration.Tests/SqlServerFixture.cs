using System.Collections.Concurrent;
using System.Text.Json;
using MeowQuery.Connectors.SqlServer;
using MeowQuery.Core;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Connectors;
using MeowQuery.Core.Sql;
using MeowQuery.Core.Tools;
using MeowQuery.Integration.Tests;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace MeowQuery.Integration.Tests;

/// <summary>One SQL Server for the whole run: a container, or the server in MEOWQUERY_TEST_MSSQL (a connection string with the
/// right to create databases).</summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    private readonly ConcurrentBag<string> _created = [];
    private MsSqlContainer? _container;

    public string AdminConnectionString { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("MEOWQUERY_TEST_MSSQL") is { Length: > 0 } existing)
        {
            AdminConnectionString = existing;
            return;
        }
        _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").WithPassword("Mq-" + Guid.NewGuid().ToString("N") + "-A1").Build();
        await _container.StartAsync();
        AdminConnectionString = _container.GetConnectionString();
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
            return;
        }
        // A server of someone's own: leave it as it was. Databases go before the logins that may own something in them.
        SqlConnection.ClearAllPools();
        await RunAsync(AdminConnectionString, _created.Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>Named mq_…, as the databases are: StateAsync leaves those out, since other tests make them at the same time.</summary>
    public async Task CreateLoginAsync(string login, string password)
    {
        await RunAsync(AdminConnectionString, $"CREATE LOGIN [{login}] WITH PASSWORD = '{password}'");
        _created.Add($"DROP LOGIN [{login}]");
    }

    /// <summary>A new database with the tables the tests and the corpus use.</summary>
    public async Task<TestDatabase> CreateAsync()
    {
        var name = "mq_" + Guid.NewGuid().ToString("N");
        await RunAsync(AdminConnectionString, $"CREATE DATABASE [{name}]");
        _created.Add($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]");
        var database = new TestDatabase(new SqlConnectionStringBuilder(AdminConnectionString) { InitialCatalog = name, TrustServerCertificate = true }.ConnectionString);
        await RunAsync(database.ConnectionString,
            "CREATE TABLE dbo.t (id int IDENTITY(1,1) CONSTRAINT pk_t PRIMARY KEY, v int, name nvarchar(50) NULL, updated_at datetime2 NULL, is_deleted bit NULL, create_date date NULL, [set] int NULL, a int NULL)",
            "CREATE TABLE dbo.u (id int, v int)",
            "CREATE SEQUENCE dbo.s AS int START WITH 1",
            "CREATE PROC dbo.p AS INSERT dbo.t (v) VALUES (99)",
            "CREATE PROC dbo.sp_help_mine AS INSERT dbo.t (v) VALUES (98)",
            "INSERT dbo.t (v, name) VALUES (1, N'một'), (2, N'hai'), (3, NULL)",
            "INSERT dbo.u VALUES (1, 1)");
        return database;
    }

    public static async Task RunAsync(string connectionString, params string[] batches)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var batch in batches)
        {
            await using var command = new SqlCommand(batch, connection) { CommandTimeout = 60 };
            await command.ExecuteNonQueryAsync();
        }
    }
}

public sealed class TestDatabase(string connectionString)
{
    public string ConnectionString { get; } = connectionString;

    // One per config, as a server has, so that what a connector remembers is used again.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<MeowQueryConfig, ToolDispatcher> _dispatchers = [];

    public MeowQueryConfig Config(int maxRows = 400, int timeout = 40, int maxChars = 80_000, bool readOnly = false, IReadOnlyDictionary<string, string>? masking = null)
    {
        var b = new SqlConnectionStringBuilder(ConnectionString);
        var parts = b.DataSource.Replace("tcp:", "").Split(',');
        var env = new Dictionary<string, string>
        {
            ["P"] = b.Password, ["MEOWQUERY__Defaults__ConnectionTimeout"] = "5", ["MEOWQUERY__MaxResponseChars"] = $"{maxChars}",
            ["MEOWQUERY__Tools__0__Name"] = "execute_sql", ["MEOWQUERY__Tools__0__Source"] = "dev", ["MEOWQUERY__Tools__0__ReadOnly"] = $"{readOnly}",
            ["MEOWQUERY__Tools__1__Name"] = "search_objects", ["MEOWQUERY__Tools__1__Source"] = "dev",
            ["MEOWQUERY__Tools__2__Name"] = "explain_sql", ["MEOWQUERY__Tools__2__Source"] = "dev", ["MEOWQUERY__Tools__2__ReadOnly"] = $"{readOnly}",
        };
        foreach (var (key, value) in masking ?? new Dictionary<string, string>()) env["MEOWQUERY__Masking__" + key] = value;
        var dsn = $"sqlserver://{b.UserID}:${{P}}@{parts[0]}:{(parts.Length > 1 ? parts[1] : "1433")}/{b.InitialCatalog}?encrypt=true&trustServerCertificate=true";
        var result = ConfigLoader.Load(new ConfigInput(env, Dsn: dsn, Id: "dev", MaxRows: maxRows, QueryTimeout: timeout));
        Assert.Empty(result.Errors);
        return result.Config!;
    }

    /// <summary>A tool call as the MCP host makes it, failures mapped as it maps them.</summary>
    public async Task<JsonElement> CallAsync(MeowQueryConfig config, ToolKind kind, object arguments, CancellationToken ct = default)
    {
        var tool = new ToolRegistry(config).Tools.Single(t => t.Kind == kind);
        var dispatcher = _dispatchers.GetValue(config, c => new ToolDispatcher(c, s => new SqlServerConnector(s, c.Defaults)));
        return await AnswerAsync(config, () => dispatcher.CallAsync(tool, JsonSerializer.SerializeToElement(arguments).EnumerateObject().ToDictionary(p => p.Name, p => p.Value), ct));
    }

    public Task<JsonElement> SqlAsync(string sql, bool readOnly = false, int maxRows = 400, int timeout = 40, CancellationToken ct = default) =>
        CallAsync(Config(maxRows, timeout, readOnly: readOnly), ToolKind.ExecuteSql, new { sql }, ct);

    public Task<JsonElement> ExplainAsync(string sql, bool analyze = false, bool readOnly = false, int timeout = 40, int maxChars = 80_000) =>
        CallAsync(Config(timeout: timeout, maxChars: maxChars, readOnly: readOnly), ToolKind.ExplainSql, new { sql, analyze });

    /// <summary>Read-only mode with the classifier left out: layer 2 alone.</summary>
    public Task<JsonElement> Layer2Async(string sql)
    {
        var config = Config();
        var request = new ExecuteRequest(SqlScript.Parse(sql, SqlDialect.TSql, readOnly: false), true, 400, 80_000, null);
        return AnswerAsync(config, () => new SqlServerConnector(config.Sources[0], config.Defaults).ExecuteAsync(request, default));
    }

    internal static async Task<JsonElement> AnswerAsync(MeowQueryConfig config, Func<Task<ToolResponse>> call)
    {
        ToolResponse response;
        Exception? failure = null;
        try { response = await call(); }
        catch (Exception e) when (e is not OperationCanceledException) { response = ToolResponse.From(failure = e, new Redactor(config.Sources)); }
        var json = JsonDocument.Parse(response.Json).RootElement;
        Assert.False(json.TryGetProperty("code", out var code) && code.GetString() == ErrorCodes.Internal, failure?.ToString());
        Assert.Equal(response.IsError, !json.GetProperty("success").GetBoolean());
        return json;
    }

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Changes when any row, object, sequence or identity value does.</summary>
    public Task<string> StateAsync() => ScalarAsync<string>("""
        SELECT CONCAT((SELECT COUNT(*) FROM dbo.t), '/', (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.t), '/', (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.u), '/',
            (SELECT COUNT(*) FROM sys.objects), '/', (SELECT MAX(modify_date) FROM sys.objects WHERE is_ms_shipped = 0), '/', IDENT_CURRENT('dbo.t'), '/',
            (SELECT CAST(last_used_value AS int) FROM sys.sequences), '/', (SELECT COUNT(*) FROM sys.databases WHERE name NOT LIKE 'mq[_]%'), '/',
            (SELECT COUNT(*) FROM sys.server_principals WHERE name NOT LIKE 'mq[_]%'), '/', (SELECT COUNT(*) FROM sys.database_permissions))
        """);
}

internal static class Answers
{
    public static string? Code(this JsonElement answer) => answer.TryGetProperty("code", out var code) ? code.GetString() : null;

    public static string Error(this JsonElement answer) => answer.GetProperty("error").GetString()!;

    public static JsonElement Data(this JsonElement answer) => answer.TryGetProperty("data", out var data) ? data : throw new InvalidOperationException(answer.GetRawText());

    public static JsonElement Statement(this JsonElement answer, int index = 0) => answer.Data().GetProperty("statements")[index];

    public static string Rows(this JsonElement answer, int index = 0) => answer.Statement(index).GetProperty("rows").GetRawText();
}
