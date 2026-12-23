using MeowQuery.Connectors.SqlServer;
using MeowQuery.Core;
using MeowQuery.Core.Configuration;
using Microsoft.Data.SqlClient;

namespace MeowQuery.Integration.Tests;

/// <summary>FR-1.6 against a made-up server that notes which account logs in. That a real domain accepts it is checked by hand.</summary>
public sealed class NtlmTests : IDisposable
{
    private const string Password = "Not-The-Password-1";
    private readonly FakeNtlmServer? _server = OperatingSystem.IsWindows() ? new() : null;
    private readonly string _run = Guid.NewGuid().ToString("N")[..8];

    public void Dispose()
    {
        _server?.Dispose();
        if (_server is not null) Assert.Empty(_server.Errors);
    }

    private SqlServerConnector Connector(string id, string authentication)
    {
        var dsn = authentication == "integrated" ? "sqlserver://" : $"sqlserver://{authentication}:${{P}}@";
        var kind = authentication == "integrated" ? "integrated" : "ntlm";
        var loaded = ConfigLoader.Load(new ConfigInput(new Dictionary<string, string> { ["P"] = Password },
            Dsn: $"{dsn}127.0.0.1:{_server!.Port}/db?authentication={kind}&encrypt=false", Id: $"{id}-{_run}"));
        Assert.Empty(loaded.Errors);
        return new SqlServerConnector(loaded.Config!.Sources[0], loaded.Config.Defaults);
    }

    [Fact]
    public async Task Each_source_logs_in_with_its_own_account()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only");
        var sources = new[] { Connector("a", @"CORP%5Calice"), Connector("b", @"OTHER%5Cbob"), Connector("c", "integrated") };
        // One after the other first, when a pool that is shared would give the last one's connection.
        foreach (var source in sources) await source.CheckAsync(default);
        await Task.WhenAll(Enumerable.Range(0, 60).Select(i => Task.Run(() => sources[i % 3].CheckAsync(default))));
        var logins = _server!.Logins.Select(l => (l.App, l.Account)).Distinct().ToDictionary();
        Assert.Equal(@"CORP\alice", logins[$"MeowQuery (a-{_run})"]);
        Assert.Equal(@"OTHER\bob", logins[$"MeowQuery (b-{_run})"]);
        Assert.Equal(Environment.UserName, logins["MeowQuery"].Split('\\')[1], ignoreCase: true);
        Assert.Equal(3, logins.Count);
        // Pooled: not a login for each call.
        Assert.True(_server.Logins.Count <= 30, $"{_server.Logins.Count} logins");
    }

    [Fact]
    public async Task A_refused_password_is_tried_once()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only");
        _server!.Refuse = true;
        var source = Connector("r", @"CORP%5Ccarol");
        var failures = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Assert.ThrowsAsync<ToolException>(() => source.CheckAsync(default))));
        Assert.Single(_server.Logins);
        Assert.All(failures, f => Assert.Equal(ErrorCodes.SourceUnavailable, f.Code));
        Assert.All(failures, f => Assert.DoesNotContain(Password, f.ToString()));
        Assert.Single(failures, f => f.Message.Contains("untrusted domain") && f.Message.Contains("Check Domain, User and Password"));
        Assert.Equal(4, failures.Count(f => f.Message.Contains(@"CORP\carol") && f.Message.Contains("lock the account out")));
    }

    [Fact]
    public void The_password_is_not_in_the_connection_string()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only");
        var loaded = ConfigLoader.Load(new ConfigInput(new Dictionary<string, string> { ["P"] = Password }, Dsn: "sqlserver://CORP%5Cu:${P}@h?authentication=ntlm", Id: "x")).Config!;
        var b = new SqlConnectionStringBuilder(SqlServerConnector.ConnectionString(loaded.Sources[0], loaded.Defaults));
        Assert.Equal((true, "", "", 0, "MeowQuery (x)"), (b.IntegratedSecurity, b.UserID, b.Password, b.ConnectRetryCount, b.ApplicationName));
    }
}
