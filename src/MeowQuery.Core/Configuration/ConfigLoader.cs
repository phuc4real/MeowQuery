using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace MeowQuery.Core.Configuration;

/// <param name="ConfigPath">The JSON file, or null with <paramref name="Dsn"/>.</param>
/// <param name="Demo">The sample database is the only source (FR-8).</param>
/// <param name="Environment">Every environment variable, for <c>${VAR}</c> and <c>MEOWQUERY__Section__Key</c>.</param>
public sealed record ConfigInput(
    IReadOnlyDictionary<string, string> Environment,
    string? ConfigPath = null,
    string? Dsn = null,
    string? Id = null,
    int? MaxRows = null,
    int? QueryTimeout = null,
    bool IsWindows = true,
    string? WorkingDirectory = null,
    bool Demo = false);

/// <summary><see cref="Config"/> is null when there is any error.</summary>
public sealed record ConfigResult(MeowQueryConfig? Config, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)
{
    /// <summary>Where to record the errors. Null when that is not known: the config can't be read, or its Audit section is wrong.</summary>
    public AuditConfig? Audit { get; init; }
}

/// <summary>Loads and validates the config (FR-5). Connects to nothing.</summary>
public static class ConfigLoader
{
    private const string EnvPrefix = "MEOWQUERY__";

    public static ConfigResult Load(ConfigInput input)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var baseDirectory = input.WorkingDirectory ?? Directory.GetCurrentDirectory();
        IConfigurationRoot root;
        try
        {
            var builder = new ConfigurationBuilder();
            if (input.ConfigPath is { } configPath)
            {
                var full = Path.GetFullPath(configPath, baseDirectory);
                baseDirectory = Path.GetDirectoryName(full)!;
                builder.AddJsonStream(new MemoryStream(File.ReadAllBytes(full)));
            }
            builder.AddInMemoryCollection(input.Environment
                .Where(e => e.Key.StartsWith(EnvPrefix, StringComparison.OrdinalIgnoreCase) && !(input.Demo && IsOfSources(e.Key[EnvPrefix.Length..])))
                .Select(e => KeyValuePair.Create(e.Key[EnvPrefix.Length..].Replace("__", ":", StringComparison.Ordinal), (string?)e.Value)));
            builder.AddInMemoryCollection(FromFlags(input));
            root = builder.Build();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or InvalidDataException or JsonException or ArgumentException)
        {
            return new ConfigResult(null, [$"cannot read the config file '{input.ConfigPath}': {(e.InnerException ?? e).Message}"], warnings);
        }

        var reader = new SectionReader(root, "", input.Environment, errors);
        var defaults = ReadDefaults(reader.Object("Defaults"));
        var sources = ReadSources(reader, new SourceReader(input.IsWindows, baseDirectory, warnings));
        var tools = ReadTools(reader, sources);
        var suffix = reader.Enum("ToolNameSuffix", Suffixes) ?? ToolNameSuffix.Auto;
        if (suffix == ToolNameSuffix.Never && sources.Count > 1)
            reader.Error("ToolNameSuffix", "'never' needs exactly one source, because two sources would have the same tool names");
        var before = errors.Count;
        var audit = ReadAudit(reader.Object("Audit"), baseDirectory, input.IsWindows);
        var auditIsRight = errors.Count == before;
        var config = new MeowQueryConfig
        {
            Defaults = defaults,
            Sources = sources.Where(s => s.Config is not null).Select(s => s.Config!).ToList(),
            Tools = tools,
            ToolNameSuffix = suffix,
            MaxResponseChars = reader.Int("MaxResponseChars", 1_000, 10_000_000) ?? 80_000,
            Masking = ReadMasking(reader.Object("Masking"), sources),
            Audit = audit,
        };
        reader.RejectUnknown();
        return new ConfigResult(errors.Count == 0 ? config : null, errors, warnings) { Audit = auditIsRight ? audit : null };
    }

    private static bool IsOfSources(string key) =>
        key.StartsWith("Sources__", StringComparison.OrdinalIgnoreCase) || key.StartsWith("Tools__", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<KeyValuePair<string, string?>> FromFlags(ConfigInput input)
    {
        if (input.Demo)
        {
            yield return new("Sources:0:Id", "demo");
            yield return new("Sources:0:Dsn", "sqlite:///:memory:");
            yield return new("Sources:0:Description", "Sample shop, all made up.");
            yield return new("Masking:Enabled", "true");
            yield return new("Masking:Presets:0", "pii");
        }
        if (input.Dsn is not null)
        {
            yield return new("Sources:0:Id", input.Id ?? "default");
            yield return new("Sources:0:Dsn", input.Dsn);
        }
        if (input.MaxRows is { } rows) yield return new("Defaults:MaxRows", rows.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (input.QueryTimeout is { } timeout) yield return new("Defaults:QueryTimeout", timeout.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static DefaultsConfig ReadDefaults(SectionReader r)
    {
        var defaults = new DefaultsConfig(
            r.Int("MaxRows", 0, int.MaxValue - 1) ?? 400,
            r.Int("QueryTimeout", 1, 3_600) ?? 40,
            r.Int("ConnectionTimeout", 1, 300) ?? 15);
        r.RejectUnknown();
        return defaults;
    }

    private static List<(string? Id, SourceConfig? Config)> ReadSources(SectionReader root, SourceReader sourceReader)
    {
        var sources = new List<(string? Id, SourceConfig? Config)>();
        foreach (var r in root.Objects("Sources"))
        {
            var id = r.String("Id");
            if (id is null) r.Error("Id", "is required");
            else if (!SourceReader.IsValidId(id))
                r.Error("Id", $"'{r.Raw("Id")}' is not valid. Use at most 24 lower-case letters and digits, with single '_' or '-' between them");
            else if (sources.Any(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)))
                r.Error("Id", $"'{id}' is used by another source");
            sources.Add((id, sourceReader.Read(r, id ?? "?")));
            r.RejectUnknown();
        }
        if (sources.Count == 0) root.Error("Sources", "at least one source is required");
        return sources;
    }

    private static List<ToolConfig> ReadTools(SectionReader root, List<(string? Id, SourceConfig? Config)> sources)
    {
        var tools = new List<ToolConfig>();
        foreach (var r in root.Objects("Tools"))
        {
            var name = r.Enum("Name", ToolNames);
            if (name is null && r.Raw("Name") is null) r.Error("Name", "is required");
            var source = r.String("Source");
            if (source is null) r.Error("Source", "is required");
            else if (sources.All(s => s.Id != source)) r.Error("Source", $"there is no source '{r.Raw("Source")}'");
            var readOnly = r.Bool("ReadOnly") ?? false;
            var maxRows = r.Int("MaxRows", 0, int.MaxValue - 1);
            r.RejectUnknown();
            if (name is null || source is null) continue;
            var toolName = Core.Tools.ToolRegistry.BaseName(name.Value);
            if (tools.Any(t => t.Name == toolName && t.Source == source)) r.Error("Name", $"'{toolName}' is listed twice for source '{source}'");
            else tools.Add(new ToolConfig(toolName, source, readOnly, maxRows));
        }
        return tools;
    }

    private static MaskingConfig ReadMasking(SectionReader r, List<(string? Id, SourceConfig? Config)> sources)
    {
        var salt = r.String("HashSalt");
        var pii = false;
        var piiVi = false;
        foreach (var (path, value) in r.Strings("Presets"))
            if (string.Equals(value, "pii", StringComparison.OrdinalIgnoreCase)) pii = true;
            else if (string.Equals(value, "pii-vi", StringComparison.OrdinalIgnoreCase)) piiVi = true;
            else r.Error("Presets", $"{path} is not a known preset. Known: pii, pii-vi");
        var rules = new List<MaskingRule>();
        foreach (var rule in r.Objects("Rules"))
        {
            var match = Match(rule);
            var strategy = rule.Enum("Strategy", Strategies);
            if (strategy is null && rule.Raw("Strategy") is null) rule.Error("Strategy", "is required");
            if (strategy == MaskingStrategy.Hash && salt is null) rule.Error("Strategy", "'hash' needs Masking.HashSalt");
            var first = rule.Int("KeepFirst", 0, 1_000);
            var last = rule.Int("KeepLast", 0, 1_000);
            if (strategy is not null and not MaskingStrategy.Partial && (first ?? last) is not null)
                rule.Error("Strategy", "KeepFirst and KeepLast are only for 'partial'");
            rule.RejectUnknown();
            if (match is not null && strategy is not null) rules.Add(new MaskingRule(match, strategy.Value, first ?? 0, last ?? 0));
        }
        var exclude = new List<string>();
        foreach (var item in r.Objects("Exclude"))
        {
            if (Match(item) is { } match) exclude.Add(match);
            item.RejectUnknown();
        }
        var masking = new MaskingConfig { Enabled = r.Bool("Enabled") ?? false, Strict = r.Enum("Mode", MaskingModes) ?? true, HashSalt = salt, PiiPreset = pii, PiiViPreset = piiVi, Rules = rules, Exclude = exclude };
        r.RejectUnknown();
        return masking;

        string? Match(SectionReader item)
        {
            var match = item.String("Match");
            if (match is null) item.Error("Match", "is required");
            else if (match.Split('.') is not { Length: 4 } parts || parts.Any(string.IsNullOrWhiteSpace))
                item.Error("Match", $"'{item.Raw("Match")}' must be source.schema.table.column ('*' matches anything)");
            else if (!parts[0].Contains('*') && !sources.Any(s => string.Equals(s.Id, parts[0], StringComparison.OrdinalIgnoreCase)))
                item.Error("Match", $"'{item.Raw("Match")}' starts with a source that does not exist");
            else return match;
            return null;
        }
    }

    private static AuditConfig ReadAudit(SectionReader r, string baseDirectory, bool isWindows)
    {
        var directory = r.String("Directory");
        var fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            isWindows ? "MeowQuery" : "meowquery", "audit");
        var audit = new AuditConfig(
            r.Bool("Enabled") ?? true,
            directory is null ? fallback : Path.GetFullPath(directory, baseDirectory),
            r.Enum("RollingInterval", Rolling) ?? AuditRolling.Day,
            r.Int("MaxFileSizeMB", 1, 10_240) ?? 100,
            r.Int("RetainedFileCount", 1, 10_000) ?? 30,
            r.Enum("SqlText", SqlTexts) ?? AuditSqlText.RedactLiterals);
        r.RejectUnknown();
        return audit;
    }

    private static readonly Dictionary<string, ToolNameSuffix> Suffixes = new()
    {
        ["auto"] = ToolNameSuffix.Auto, ["always"] = ToolNameSuffix.Always, ["never"] = ToolNameSuffix.Never,
    };

    private static readonly Dictionary<string, Tools.ToolKind> ToolNames =
        Enum.GetValues<Tools.ToolKind>().ToDictionary(Core.Tools.ToolRegistry.BaseName);

    private static readonly Dictionary<string, bool> MaskingModes = new() { ["strict"] = true, ["best-effort"] = false };

    private static readonly Dictionary<string, MaskingStrategy> Strategies = new()
    {
        ["full"] = MaskingStrategy.Full, ["partial"] = MaskingStrategy.Partial, ["email"] = MaskingStrategy.Email,
        ["hash"] = MaskingStrategy.Hash, ["null"] = MaskingStrategy.Null, ["redact-type"] = MaskingStrategy.RedactType,
    };

    private static readonly Dictionary<string, AuditRolling> Rolling = new() { ["Day"] = AuditRolling.Day, ["None"] = AuditRolling.None };

    private static readonly Dictionary<string, AuditSqlText> SqlTexts = new()
    {
        ["redact-literals"] = AuditSqlText.RedactLiterals, ["full"] = AuditSqlText.Full, ["hash-only"] = AuditSqlText.HashOnly,
    };
}
