using System.Text.Json;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Masking;

namespace MeowQuery.Core.Tools;

/// <summary>In the order the tools are listed.</summary>
public enum ToolKind { ExecuteSql, SearchObjects, ExplainSql }

public sealed record ToolHints(bool ReadOnly, bool? Destructive, bool? OpenWorld);

/// <summary>One tool as a client sees it, with what a call to it needs.</summary>
public sealed record ToolDefinition(
    string Name, ToolKind Kind, string Description, JsonElement InputSchema, ToolHints Hints, SourceConfig Source, bool ReadOnly, int MaxRows);

/// <summary>The tools the config asks for (FR-2.1, FR-2.2). The same config gives the same definitions in the same order on
/// every start (FR-2.6), so nothing tunable goes in a description.</summary>
public sealed class ToolRegistry
{
    private const int MaxDescription = 200;
    private readonly Dictionary<string, ToolDefinition> _byName;

    public ToolRegistry(MeowQueryConfig config, bool forceReadOnly = false)
    {
        var suffix = config.ToolNameSuffix == ToolNameSuffix.Always || (config.ToolNameSuffix == ToolNameSuffix.Auto && config.Sources.Count > 1);
        var masking = MaskingEngine.For(config.Masking);
        Tools = config.Sources.SelectMany(source =>
        {
            var listed = config.Tools.Where(t => t.Source == source.Id).ToList();
            return Enum.GetValues<ToolKind>()
                .Select(kind => (Kind: kind, Entry: listed.Find(t => t.Name == BaseName(kind))))
                .Where(t => listed.Count == 0 || t.Entry is not null)
                .Select(t => Define(t.Kind, source, suffix, forceReadOnly || t.Entry is { ReadOnly: true }, t.Entry?.MaxRows ?? source.MaxRows ?? config.Defaults.MaxRows, masking?.Covers(source.Id) == true));
        }).ToList();
        _byName = Tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
    }

    public IReadOnlyList<ToolDefinition> Tools { get; }

    public ToolDefinition? Find(string name) => _byName.GetValueOrDefault(name);

    public static string BaseName(ToolKind kind) => kind switch
    {
        ToolKind.ExecuteSql => "execute_sql",
        ToolKind.SearchObjects => "search_objects",
        _ => "explain_sql",
    };

    private static ToolDefinition Define(ToolKind kind, SourceConfig source, bool suffix, bool readOnly, int maxRows, bool masked)
    {
        var name = suffix ? $"{BaseName(kind)}_{source.Id}" : BaseName(kind);
        var (description, schema, hints) = kind switch
        {
            ToolKind.ExecuteSql => (
                $"Execute {(readOnly ? "read-only " : "")}SQL on the {source.Id} ({source.Engine.Name()}) database.{(masked ? " Personal data is masked." : "")}{About(source)}",
                ExecuteSchema,
                new ToolHints(readOnly, !readOnly, false)),
            ToolKind.SearchObjects => (
                "Search database objects. Start with detail_level=names, then drill down.",
                SearchSchema,
                new ToolHints(true, null, null)),
            _ => readOnly
                ? ("Show a query's execution plan (estimated plan only).", ExplainReadOnlySchema, new ToolHints(true, null, null))
                : ("Show a query's execution plan. analyze=true runs it in a rolled-back transaction and returns the actual plan. Identity values, sequences and some trigger effects are not rolled back.",
                    ExplainSchema, new ToolHints(false, false, null)),
        };
        return new ToolDefinition(name, kind, description, schema, hints, source, readOnly || kind == ToolKind.SearchObjects, maxRows);
    }

    private static string About(SourceConfig source)
    {
        if (source.Description?.Trim() is not { Length: > 0 } text) return "";
        if (text.Length > MaxDescription) text = text[..(char.IsHighSurrogate(text[MaxDescription - 1]) ? MaxDescription - 1 : MaxDescription)];
        return " " + text;
    }

    private static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement;

    private static readonly JsonElement ExecuteSchema = Schema(
        """{"type":"object","properties":{"sql":{"type":"string","description":"SQL statement(s), ';'-separated"}},"required":["sql"]}""");

    private static readonly JsonElement SearchSchema = Schema(
        """{"type":"object","properties":{"object_type":{"type":"string","enum":["schema","table","view","column","procedure","function","index"]},"pattern":{"type":"string","description":"LIKE pattern, default %"},"schema":{"type":"string"},"table":{"type":"string","description":"Requires schema; for column/index"},"detail_level":{"type":"string","enum":["names","summary","full"]},"limit":{"type":"integer","minimum":1,"maximum":1000}},"required":["object_type"]}""");

    private static readonly JsonElement ExplainSchema = Schema(
        """{"type":"object","properties":{"sql":{"type":"string","description":"Query to explain"},"analyze":{"type":"boolean","description":"Actual plan (executes, then rolls back)"}},"required":["sql"]}""");

    private static readonly JsonElement ExplainReadOnlySchema = Schema(
        """{"type":"object","properties":{"sql":{"type":"string","description":"Query to explain"}},"required":["sql"]}""");
}
