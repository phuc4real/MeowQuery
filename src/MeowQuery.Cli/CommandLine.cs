using System.CommandLine;
using System.Globalization;
using MeowQuery.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace MeowQuery.Cli;

/// <summary>The flags after their environment variables are applied (FR-7).</summary>
internal sealed record CliOptions(ConfigInput Input, bool ReadOnly, bool Validate, LogLevel LogLevel);

internal sealed class CommandLine
{
    private readonly Option<string?> _config = new("--config") { Description = "JSON config file [env: MEOWQUERY_CONFIG]", HelpName = "path" };
    private readonly Option<string?> _dsn = new("--dsn") { Description = "One source, without a config file [env: MEOWQUERY_DSN]", HelpName = "dsn" };
    private readonly Option<string?> _id = new("--id") { Description = "Source id for --dsn (default: default) [env: MEOWQUERY_ID]", HelpName = "id" };
    private readonly Option<bool> _readOnly = new("--readonly") { Description = "Force every tool read-only [env: MEOWQUERY_READONLY]" };
    private readonly Option<string?> _maxRows = new("--max-rows") { Description = "Default row cap, 0 = unlimited (default: 400) [env: MEOWQUERY_MAX_ROWS]", HelpName = "n" };
    private readonly Option<string?> _timeout = new("--query-timeout") { Description = "Default query timeout in seconds (default: 40) [env: MEOWQUERY_QUERY_TIMEOUT]", HelpName = "s" };
    private readonly Option<bool> _demo = new("--demo") { Description = "A sample SQLite database in memory, read-only, with masking on" };
    private readonly Option<bool> _validate = new("--validate") { Description = "Check the config and connectivity, then exit" };
    private readonly Option<string?> _logLevel = new("--log-level") { Description = "Log level on stderr (default: Information) [env: MEOWQUERY_LOG_LEVEL]", HelpName = "level" };

    public CommandLine()
    {
        Root = new RootCommand("MeowQuery: a local MCP server (stdio) for SQL Server, PostgreSQL and SQLite.")
        {
            _config, _dsn, _id, _readOnly, _maxRows, _timeout, _demo, _validate, _logLevel,
        };
        Root.Options.OfType<VersionOption>().Single().Aliases.Add("-v");
    }

    public RootCommand Root { get; }

    /// <summary>The library's messages quote the arguments, and one may be a DSN with a password. Only flag names stay.</summary>
    public static string WithoutValues(string message, IEnumerable<string> args) =>
        args.Select(a => a.StartsWith('-') ? a.IndexOfAny(['=', ':']) is var i and >= 0 ? a[(i + 1)..] : "" : a)
            .Where(v => v.Length > 0).OrderByDescending(v => v.Length)
            .Aggregate(message, (m, v) => m.Replace(v, Redactor.Mask, StringComparison.Ordinal));

    /// <summary>Null when <paramref name="errors"/> got any.</summary>
    public CliOptions? Read(ParseResult parsed, IReadOnlyDictionary<string, string> env, List<string> errors)
    {
        var config = parsed.GetValue(_config);
        var dsn = parsed.GetValue(_dsn);
        var id = parsed.GetValue(_id);
        var demo = parsed.GetValue(_demo);
        if (demo && (config ?? dsn ?? id) is not null) errors.Add("--demo cannot be combined with --config, --dsn or --id");
        if (config is not null && dsn is not null) errors.Add("--config and --dsn cannot be combined");
        // A flag wins over the other one's environment variable.
        if (config is null && dsn is null && !demo)
        {
            config = Env("MEOWQUERY_CONFIG");
            dsn = Env("MEOWQUERY_DSN");
            if (config is not null && dsn is not null) errors.Add("MEOWQUERY_CONFIG and MEOWQUERY_DSN cannot be combined");
        }
        if (config is null && dsn is null && !demo) errors.Add("give --config <path>, --dsn <dsn> or --demo");
        if (id is not null && dsn is null && !demo) errors.Add("--id goes with --dsn. In a config file, the source has its own Id");

        var input = new ConfigInput(
            env, config, dsn, id ?? Env("MEOWQUERY_ID"),
            Number(_maxRows, "MEOWQUERY_MAX_ROWS"), Number(_timeout, "MEOWQUERY_QUERY_TIMEOUT"), OperatingSystem.IsWindows(), Demo: demo);

        var readOnly = parsed.GetValue(_readOnly);
        if (!readOnly && env.TryGetValue("MEOWQUERY_READONLY", out var text) && !bool.TryParse(text, out readOnly))
        {
            if (text is "0" or "1") readOnly = text == "1";
            else errors.Add($"MEOWQUERY_READONLY: '{text}' is not true or false");
        }

        var level = LogLevel.Information;
        var levelText = parsed.GetValue(_logLevel) ?? Env("MEOWQUERY_LOG_LEVEL");
        if (levelText is not null && (int.TryParse(levelText, out _) || !Enum.TryParse(levelText, ignoreCase: true, out level)))
            errors.Add($"--log-level: '{levelText}' is not one of: {string.Join(", ", Enum.GetNames<LogLevel>())}");

        return errors.Count == 0 ? new CliOptions(input, readOnly || demo, parsed.GetValue(_validate), level) : null;

        string? Env(string name) => env.TryGetValue(name, out var value) && value.Length > 0 ? value : null;

        int? Number(Option<string?> option, string variable)
        {
            if ((parsed.GetValue(option) ?? Env(variable)) is not { } value) return null;
            if (int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) return n;
            errors.Add($"{option.Name}: '{value}' is not a whole number");
            return null;
        }
    }
}
