using System.Collections;
using MeowQuery.Cli;
using MeowQuery.Core;
using MeowQuery.Core.Auditing;
using MeowQuery.Connectors.PostgreSql;
using MeowQuery.Connectors.Sqlite;
using MeowQuery.Connectors.SqlServer;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Connectors;
using MeowQuery.Core.Masking;
using MeowQuery.Core.Tools;
using Microsoft.Extensions.Logging;

const int Ok = 0, ConnectionError = 1, ConfigError = 2;
// The stop has 1 s in all (FR-6), and up to half of it goes to a call that is slow to cancel.
var auditGrace = TimeSpan.FromMilliseconds(300);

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
if (loaded.Config is not { } config) return await RefuseAsync(loaded.Errors, new Redactor([]));

var warnings = loaded.Warnings.ToList();
if (config.Masking.Enabled) warnings.Add(config.Masking.Strict ? MaskingEngine.StrictNotice : MaskingEngine.BestEffortNotice);
// Nobody may take unmasked rows for masked ones (FR-10.4).
var masks = config.Masking.HasRules;
if (config.Masking.Enabled && !masks) warnings.Add("Masking.Enabled is true, but there are no Rules and no Presets, so nothing is masked");
if (!config.Masking.Enabled && masks) warnings.Add("Masking has Rules or Presets, but Enabled is not true, so nothing is masked");
// The text isn't shown: a part of a password that holds a ';' looks like an unknown key.
var refused = config.Sources.Where(s => s.ConnectionString is not null && !Accepts(s)).ToList();
if (refused.Count > 0)
    return await RefuseAsync([.. refused.Select(s => $"Source {s.Id}: ConnectionString has a key or a value that the driver doesn't accept (its text is not shown, it may hold a password)")], new Redactor(config.Sources));
var registry = new ToolRegistry(config, options.ReadOnly);
// A file that no tool may make has to be there (FR-1.4).
var missing = config.Sources.Where(s => s.Engine == DbEngine.Sqlite && !MayCreate(s) && !SqliteConnector.FileExists(s)).ToList();
if (missing.Count > 0) return await RefuseAsync([.. missing.Select(s => $"Source {s.Id}: the file '{s.FilePath}' does not exist, and the source's tools are read-only, so none of them can make it")], new Redactor(config.Sources));
var dispatcher = new ToolDispatcher(config, Connect);

if (options.Validate)
{
    foreach (var warning in warnings) StandardStreams.Error.WriteLine($"warning: {warning}");
    StandardStreams.Error.WriteLine($"The config is valid ({config.Sources.Count} source(s)).");
    var checks = await Task.WhenAll(config.Sources.Select(async source =>
    {
        try
        {
            await dispatcher.Connector(source.Id).CheckAsync(CancellationToken.None);
            return (source.Id, Problem: (string?)null, Warning: await WriteWarningAsync(source));
        }
        catch (Exception e) when (e is ToolException or System.Data.Common.DbException)
        {
            return (source.Id, Problem: new Redactor(config.Sources).Redact(e.Message), Warning: null);
        }
    }));
    foreach (var (id, problem, warning) in checks)
    {
        StandardStreams.Error.WriteLine($"  - {id}: {problem ?? "connected"}");
        if (warning is not null) StandardStreams.Error.WriteLine($"    warning: {warning}");
    }
    return checks.All(c => c.Problem is null) ? Ok : ConnectionError;
}

var audit = Audit(config.Audit, new Redactor(config.Sources));
audit?.Startup(config.Sources);
await McpHost.RunAsync(registry, dispatcher.CallAsync, new Redactor(config.Sources), StandardStreams.OpenInput(), StandardStreams.OpenOutput(), options.LogLevel, log =>
{
    foreach (var warning in warnings) log.LogWarning("{Warning}", warning);
    foreach (var source in config.Sources) log.LogInformation("Source {Id}: {Source}", source.Id, source);
}, audit);
if (audit is not null)
{
    audit.Shutdown();
    await audit.CompleteAsync(auditGrace);
}
return Ok;

// Not through the host's log, which is gone when the last events are written.
AuditLogger? Audit(AuditConfig settings, Redactor redactor) => AuditLogger.For(settings, AppInfo.Version, redactor, text =>
{
    if (options.LogLevel <= LogLevel.Warning) StandardStreams.Error.WriteLine($"warning: {text}");
});

// Read-only tools on a login that may write rest on MeowQuery's own check, above all on SQL Server (R-1).
async Task<string?> WriteWarningAsync(SourceConfig source)
{
    var tools = registry.Tools.Where(t => t.Source == source && t.Kind != ToolKind.SearchObjects).ToList();
    if (tools.Count == 0 || tools.Any(t => !t.ReadOnly)) return null;
    try
    {
        return await dispatcher.Connector(source.Id).WritableAsync(CancellationToken.None) is { } where
            ? $"the tools are read-only, but the login may write to {where}. Use a login that can only read, so that the database refuses a write too"
            : null;
    }
    catch (Exception e) when (e is ToolException or System.Data.Common.DbException)
    {
        return "the tools are read-only, but whether the login may write could not be checked";
    }
}

async Task<int> RefuseAsync(IReadOnlyList<string> reasons, Redactor redactor)
{
    // --validate starts no server, so it leaves no trace.
    if (!options.Validate && loaded.Audit is { } settings && Audit(settings, redactor) is { } log)
    {
        log.ConfigError(reasons);
        await log.CompleteAsync(auditGrace);
    }
    return Fail(reasons);
}

bool Accepts(SourceConfig source) => source.Engine switch
{
    DbEngine.SqlServer => SqlServerConnector.Accepts(source, config.Defaults),
    DbEngine.PostgreSql => PostgresConnector.Accepts(source, config.Defaults),
    _ => SqliteConnector.Accepts(source),
};

IDbConnector Connect(SourceConfig source) => source.Engine switch
{
    DbEngine.SqlServer => new SqlServerConnector(source, config.Defaults),
    DbEngine.PostgreSql => new PostgresConnector(source, config.Defaults),
    _ => new SqliteConnector(source, config.Defaults, MayCreate(source), options.Input.Demo ? DemoSql() : null),
};

bool MayCreate(SourceConfig source) => registry.Tools.Any(t => t.Source == source && t.Kind == ToolKind.ExecuteSql && !t.ReadOnly);

static string DemoSql()
{
    using var reader = new StreamReader(typeof(CommandLine).Assembly.GetManifestResourceStream("demo.sql")!);
    return reader.ReadToEnd();
}

static int Fail(IEnumerable<string> reasons)
{
    StandardStreams.Error.WriteLine("MeowQuery cannot start:");
    foreach (var reason in reasons) StandardStreams.Error.WriteLine($"  - {reason}");
    return ConfigError;
}
