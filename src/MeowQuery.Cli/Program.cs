using System.Collections;
using MeowQuery.Cli;
using MeowQuery.Core;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Tools;
using Microsoft.Extensions.Logging;

const int Ok = 0, ConfigError = 2;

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
if (config.Masking.Enabled) warnings.Add("Masking is configured but not built yet: results are NOT masked");
if (config.Sources.Any(s => s.Engine == DbEngine.Sqlite)) warnings.Add("SQLite sources are not built yet: calls to them fail");
if (config.Sources.Any(s => s.Authentication != SqlServerAuth.Sql)) warnings.Add("Authentication 'integrated' and 'ntlm' are not built yet: calls to those sources fail");

if (options.Validate)
{
    foreach (var warning in warnings) StandardStreams.Error.WriteLine($"warning: {warning}");
    StandardStreams.Error.WriteLine($"The config is valid ({config.Sources.Count} source(s)). Connectivity was NOT checked: no connector is built yet.");
    return Ok;
}

var registry = new ToolRegistry(config, options.ReadOnly);
await McpHost.RunAsync(registry, NotBuilt, new Redactor(config.Sources), StandardStreams.OpenInput(), StandardStreams.OpenOutput(), options.LogLevel, log =>
{
    foreach (var warning in warnings) log.LogWarning("{Warning}", warning);
    foreach (var source in config.Sources) log.LogInformation("Source {Id}: {Source}", source.Id, source);
});
return Ok;

static Task<ToolResponse> NotBuilt(ToolDefinition tool, IDictionary<string, System.Text.Json.JsonElement> arguments, CancellationToken ct) =>
    Task.FromResult(ToolResponse.Error(ErrorCodes.Internal, $"'{tool.Name}' is not built yet."));

static int Fail(IEnumerable<string> reasons)
{
    StandardStreams.Error.WriteLine("MeowQuery cannot start:");
    foreach (var reason in reasons) StandardStreams.Error.WriteLine($"  - {reason}");
    return ConfigError;
}
