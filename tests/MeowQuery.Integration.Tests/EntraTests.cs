using MeowQuery.Connectors.SqlServer;
using MeowQuery.Core;
using MeowQuery.Core.Configuration;
using Microsoft.Data.SqlClient;

namespace MeowQuery.Integration.Tests;

/// <summary>Entra ID (D-10) against a made-up server and token service. That a real tenant accepts it needs an Azure database.</summary>
public sealed class EntraTests : IDisposable
{
    private static readonly string[] Variables = ["IDENTITY_ENDPOINT", "IDENTITY_HEADER", "AZURE_TOKEN_CREDENTIALS"];
    private readonly FakeEntraServer _server = new();

    public EntraTests()
    {
        Environment.SetEnvironmentVariable("IDENTITY_ENDPOINT", _server.IdentityEndpoint);
        Environment.SetEnvironmentVariable("IDENTITY_HEADER", "fake");
        // Of all that entra-default would try, only this. The test must not find the account of whoever runs it.
        Environment.SetEnvironmentVariable("AZURE_TOKEN_CREDENTIALS", "ManagedIdentityCredential");
    }

    public void Dispose()
    {
        foreach (var name in Variables) Environment.SetEnvironmentVariable(name, null);
        _server.Dispose();
        Assert.Empty(_server.Errors);
    }

    private SqlServerConnector Connector(SqlServerAuth auth, string? user = null) => new(new SourceConfig
    {
        // Not through the config, which wants encryption: the made-up server has none.
        Id = "entra", Engine = DbEngine.SqlServer, Host = "127.0.0.1", Port = _server.Port, Database = "db", Authentication = auth, User = user, Encrypt = false, MaxPoolSize = 5,
    }, new DefaultsConfig(400, 40, 15));

    [Theory]
    [InlineData(SqlServerAuth.EntraManagedIdentity, null)]
    [InlineData(SqlServerAuth.EntraManagedIdentity, "11111111-1111-1111-1111-111111111111")]
    [InlineData(SqlServerAuth.EntraDefault, null)]
    public async Task The_token_of_the_identity_logs_in(SqlServerAuth auth, string? user)
    {
        var source = Connector(auth, user);
        await source.CheckAsync(default);
        await source.CheckAsync(default);
        // Pooled, so one login.
        Assert.Equal([FakeEntraServer.Token], _server.Logins);
        // Fewer requests than logins when an earlier test has asked: the token is kept.
        Assert.All(_server.Requests, r => Assert.Contains("resource=https://database.windows.net", r));
        if (user is not null) Assert.All(_server.Requests, r => Assert.Contains(user, r));
    }

    [Theory]
    [InlineData(SqlServerAuth.EntraManagedIdentity)]
    [InlineData(SqlServerAuth.EntraDefault)]
    public async Task Without_a_token_the_source_is_unavailable(SqlServerAuth auth)
    {
        _server.Refuse = true;
        var failure = await Assert.ThrowsAsync<ToolException>(() => Connector(auth, Guid.NewGuid().ToString()).CheckAsync(default));
        Assert.Equal(ErrorCodes.SourceUnavailable, failure.Code);
        Assert.Contains("Cannot connect to source 'entra'", failure.Message);
        // Why, in Microsoft's words, and what to do where signing in is up to the user.
        Assert.Contains("No managed identity here", failure.Message);
        Assert.Equal(auth == SqlServerAuth.EntraDefault, failure.Message.EndsWith("az login"));
        Assert.NotEmpty(_server.Requests);
        Assert.Empty(_server.Logins);
    }

    [Theory]
    [InlineData("entra-default", "", SqlAuthenticationMethod.ActiveDirectoryDefault)]
    [InlineData("entra-managed-identity", "11111111-1111-1111-1111-111111111111@", SqlAuthenticationMethod.ActiveDirectoryManagedIdentity)]
    [InlineData("entra-service-principal", "11111111-1111-1111-1111-111111111111:${P}@", SqlAuthenticationMethod.ActiveDirectoryServicePrincipal)]
    public void The_connection_string(string mode, string login, SqlAuthenticationMethod method)
    {
        var loaded = ConfigLoader.Load(new ConfigInput(new Dictionary<string, string> { ["P"] = "Not-The-Secret-1" }, Dsn: $"sqlserver://{login}h.database.windows.net/db?authentication={mode}", Id: "x"));
        Assert.Empty(loaded.Errors);
        var b = new SqlConnectionStringBuilder(SqlServerConnector.ConnectionString(loaded.Config!.Sources[0], loaded.Config.Defaults));
        Assert.Equal((method, false, SqlConnectionEncryptOption.Mandatory), (b.Authentication, b.IntegratedSecurity, b.Encrypt));
        Assert.Equal(login.Contains("${P}") ? "Not-The-Secret-1" : "", b.Password);
        Assert.True(SqlServerConnector.Accepts(loaded.Config.Sources[0], loaded.Config.Defaults));
        Assert.DoesNotContain("Not-The-Secret-1", loaded.Config.Sources[0].ToString());
    }
}
