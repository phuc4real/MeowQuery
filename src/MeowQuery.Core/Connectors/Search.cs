using System.Text.Json;

namespace MeowQuery.Core.Connectors;

public enum ObjectType { Schema, Table, View, Column, Procedure, Function, Index }

public enum DetailLevel { Names, Summary, Full }

public sealed record SearchRequest(ObjectType Type, string Pattern, string? Schema, string? Table, DetailLevel Detail, int Limit)
{
    private static readonly string[] Known = ["object_type", "pattern", "schema", "table", "detail_level", "limit"];

    /// <exception cref="ToolException">A bad argument (FR-2.4).</exception>
    public static SearchRequest From(IDictionary<string, JsonElement> arguments)
    {
        if (arguments.Keys.FirstOrDefault(k => !Known.Contains(k)) is { } unknown) throw Bad($"Unknown argument '{unknown}'. Known: {string.Join(", ", Known)}.");
        var type = Choice<ObjectType>("object_type") ?? throw Bad("'object_type' is required.");
        var schema = Text("schema");
        var table = Text("table");
        if (table is not null && schema is null) throw Bad("'table' requires 'schema'.");
        if (table is not null && type is not (ObjectType.Column or ObjectType.Index)) throw Bad("'table' is only for object_type 'column' and 'index'.");
        var limit = 100;
        if (Given("limit") is { } l && (l.ValueKind != JsonValueKind.Number || !l.TryGetInt32(out limit) || limit is < 1 or > 1000)) throw Bad("'limit' must be a whole number from 1 to 1000.");
        return new SearchRequest(type, Text("pattern") ?? "%", schema, table, Choice<DetailLevel>("detail_level") ?? DetailLevel.Names, limit);

        JsonElement? Given(string name) => arguments.TryGetValue(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

        string? Text(string name)
        {
            if (Given(name) is not { } v) return null;
            if (v.ValueKind != JsonValueKind.String) throw Bad($"'{name}' must be a string.");
            return v.GetString() is { Length: > 0 } s ? s : null;
        }

        T? Choice<T>(string name) where T : struct, Enum
        {
            if (Text(name) is not { } text) return null;
            var names = Enum.GetNames<T>().Select(n => n.ToLowerInvariant()).ToList();
            var at = names.IndexOf(text);
            return at >= 0 ? Enum.GetValues<T>()[at] : throw Bad($"'{name}' must be one of: {string.Join(", ", names)}.");
        }

        static ToolException Bad(string message) => new(ErrorCodes.Validation, message);
    }
}

public sealed record ColumnInfo(string Name, string Type, bool Nullable, string? Default, string? Description);

public sealed record IndexInfo(string Name, IReadOnlyList<string> Columns, bool Unique, bool Primary);

/// <summary>What a search found, filled as far as its detail level asks.</summary>
public sealed record DbObject(string Name)
{
    /// <summary>Null for a schema.</summary>
    public string? Schema { get; init; }

    /// <summary>For a column or an index.</summary>
    public string? Table { get; init; }

    public string? Comment { get; init; }
    public int? ColumnCount { get; init; }

    /// <summary>An estimate from the catalog; null for a view.</summary>
    public long? RowCount { get; init; }

    public IReadOnlyList<ColumnInfo> Columns { get; init; } = [];
    public IReadOnlyList<IndexInfo> Indexes { get; init; } = [];

    /// <summary>For a column.</summary>
    public ColumnInfo? Column { get; init; }

    /// <summary>For an index.</summary>
    public IndexInfo? Index { get; init; }
}

/// <param name="More">There were more objects than the limit.</param>
public sealed record SearchResult(IReadOnlyList<DbObject> Objects, bool More);
