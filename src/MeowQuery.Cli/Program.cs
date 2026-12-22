using System.Collections;
using MeowQuery.Cli;
using MeowQuery.Core;
using MeowQuery.Connectors.PostgreSql;
using MeowQuery.Connectors.SqlServer;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Connectors;
using MeowQuery.Core.Tools;
using Microsoft.Extensions.Logging;

const int Ok = 0, ConnectionError = 1, ConfigError = 2;

var env = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
// On Windows a parent such as Git Bash can pass two names that differ only in case.
foreach (DictionaryEntry e in Environment.GetEnvironmentVariables()) env.TryAdd((string)e.Key, (string?)e.Value ?? "");

var commandLine = new CommandLine();
CliOptions? options = null;
var errors = new List<string>();
commandLine.Root.SetAction(result => { options = commandLine.Read(result, env, errors); });
var parsed = commandLine.Root.Parse(args);
// The library would print help on stdout after a parse error.
if (parsed.Errors.Count > 0) return Fail(parsed.Errors.Select(e => CommandLine.WithoutValues(e.Message, args)));

var handled = await parsed.InvokeAsync();
if (errors.Count > 0) return Fail(errors);
if (options is null) return handled; // --help or --version

var loaded = ConfigLoader.Load(options.Input);
if (loaded.Config is not { } config) return Fail(loaded.Errors);

var warnings = loaded.Warnings.ToList();
// Nobody may take unmasked rows for masked ones (FR-10.4).
if (config.Masking.Enabled) return Fail(["Masking.Enabled: masking is not built yet, so results would NOT be masked. Set it to false to start anyway"]);
foreach (var source in config.Sources.Where(s => !IsBuilt(s))) warnings.Add($"Source {source.Id}: {ToolDispatcher.NotBuilt(source)} Calls to it fail");
// The text isn't shown: a part of a password that holds a ';' looks like an unknown key.
var refused = config.Sources.Where(s => s.ConnectionString is not null && IsBuilt(s) && !Accepts(s)).ToList();
if (refused.Count > 0) return Fail(refused.Select(s => $"Source {s.Id}: ConnectionString has a key or a value that the driver doesn't accept (its text is not shown, it may hold a password)"));
var dispatcher = new ToolDispatcher(config, Connect);

if (options.Validate)
{
    foreach (var warning in warnings) StandardStreams.Error.WriteLine($"warning: {warning}");
    StandardStreams.Error.WriteLine($"The config is valid ({config.Sources.Count} source(s)).");
    var checks = await Task.WhenAll(config.Sources.Select(async source =>
    {
        if (dispatcher.Connector(source.Id) is not { } connector) return (source.Id, Problem: "NOT checked");
        try
        {
            await connector.CheckAsync(CancellationToken.None);
            return (source.Id, Problem: null);
        }
        catch (Exception e) when (e is ToolException or System.Data.Common.DbException)
        {
            return (source.Id, Problem: (string?)new Redactor(config.Sources).Redact(e.Message));
        }
    }));
    foreach (var (id, problem) in checks) StandardStreams.Error.WriteLine($"  - {id}: {problem ?? "connected"}");
    return checks.All(c => c.Problem is null) ? Ok : ConnectionError;
}

var registry = new ToolRegistry(config, options.ReadOnly);
await McpHost.RunAsync(registry, dispatcher.CallAsync, new Redactor(config.Sources), StandardStreams.OpenInput(), StandardStreams.OpenOutput(), options.LogLevel, log =>
{
    foreach (var warning in warnings) log.LogWarning("{Warning}", warning);
    foreach (var source in config.Sources) log.LogInformation("Source {Id}: {Source}", source.Id, source);
});
return Ok;

bool Accepts(SourceConfig source) => source.Engine == DbEngine.SqlServer ? SqlServerConnector.Accepts(source, config.Defaults) : PostgresConnector.Accepts(source, config.Defaults);

IDbConnector? Connect(SourceConfig source) =>
    !IsBuilt(source) ? null : source.Engine == DbEngine.SqlServer ? new SqlServerConnector(source, config.Defaults) : new PostgresConnector(source, config.Defaults);

static bool IsBuilt(SourceConfig source) => source is { Engine: DbEngine.SqlServer, Authentication: SqlServerAuth.Sql } or { Engine: DbEngine.PostgreSql };

static int Fail(IEnumerable<string> reasons)
{
    StandardStreams.Error.WriteLine("MeowQuery cannot start:");
    foreach (var reason in reasons) StandardStreams.Error.WriteLine($"  - {reason}");
    return ConfigError;
}
