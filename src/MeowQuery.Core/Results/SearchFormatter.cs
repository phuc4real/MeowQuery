using System.Buffers;
using System.Text;
using System.Text.Json;
using MeowQuery.Core.Connectors;
using MeowQuery.Core.Masking;
using MeowQuery.Core.Tools;

namespace MeowQuery.Core.Results;

/// <summary>The answer of <c>search_objects</c>: the same shape on every engine (FR-2.4), cut between objects at the size cap.</summary>
public static class SearchFormatter
{
    private const int Reserve = 100;

    public static ToolResponse Format(string sourceId, SearchRequest request, SearchResult result, int maxChars, MaskingEngine? masking)
    {
        var text = new StringBuilder($$"""{"success":true,"data":{"source_id":{{JsonSerializer.Serialize(sourceId)}},"objects":[""");
        var count = 0;
        var reason = result.More ? "limit" : null;
        foreach (var item in result.Objects)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var json = new Utf8JsonWriter(buffer, ToolResponse.Options)) Write(json, item, request, column => masking?.Find(sourceId, column.Name, Origin(item, column, request.Type != ObjectType.View)) is not null);
            var entry = Encoding.UTF8.GetString(buffer.WrittenSpan);
            if (text.Length + entry.Length + 1 > maxChars - Reserve)
            {
                reason = "size";
                break;
            }
            if (count++ > 0) text.Append(',');
            text.Append(entry);
        }
        text.Append("],\"count\":").Append(count).Append(",\"truncated\":").Append(reason is null ? "false" : "true");
        if (reason is not null) text.Append(",\"truncated_reason\":\"").Append(reason).Append('"');
        return new ToolResponse(text.Append("}}").ToString(), false) { Stats = new CallStats(null, null, reason is not null, []) };
    }

    /// <summary>A column found by itself names its table; one listed under a table or view is that object's.</summary>
    private static ColumnOrigin[] Origin(DbObject item, ColumnInfo column, bool exact) => [new(item.Schema ?? "", item.Table ?? item.Name, column.Name, exact)];

    /// <param name="masked">Whether execute_sql masks the column (FR-10.4).</param>
    private static void Write(Utf8JsonWriter json, DbObject item, SearchRequest request, Func<ColumnInfo, bool> masked)
    {
        json.WriteStartObject();
        json.WriteString("name", item.Name);
        if (request.Type != ObjectType.Schema) json.WriteString("schema", item.Schema);
        if (item.Table is not null) json.WriteString("table", item.Table);
        if (request.Detail != DetailLevel.Names)
        {
            if (item.Column is { } column)
            {
                WriteColumn(json, column);
                if (request.Detail == DetailLevel.Full && masked(column)) json.WriteBoolean("masked", true);
            }
            else if (item.Index is { } index) WriteIndex(json, index);
            else
            {
                if (request.Type is ObjectType.Table or ObjectType.View)
                {
                    WriteNumber(json, "column_count", item.ColumnCount);
                    WriteNumber(json, "row_count", item.RowCount);
                }
                WriteText(json, "comment", item.Comment);
            }
        }
        if (request.Detail == DetailLevel.Full && request.Type is ObjectType.Table or ObjectType.View)
        {
            json.WriteStartArray("columns");
            foreach (var column in item.Columns)
            {
                json.WriteStartObject();
                json.WriteString("name", column.Name);
                WriteColumn(json, column);
                if (masked(column)) json.WriteBoolean("masked", true);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteStartArray("indexes");
            foreach (var index in item.Indexes)
            {
                json.WriteStartObject();
                json.WriteString("name", index.Name);
                WriteIndex(json, index);
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }
        json.WriteEndObject();
    }

    private static void WriteColumn(Utf8JsonWriter json, ColumnInfo column)
    {
        json.WriteString("type", column.Type);
        json.WriteBoolean("nullable", column.Nullable);
        WriteText(json, "default", column.Default);
        WriteText(json, "description", column.Description);
    }

    private static void WriteIndex(Utf8JsonWriter json, IndexInfo index)
    {
        json.WriteStartArray("columns");
        foreach (var name in index.Columns) json.WriteStringValue(name);
        json.WriteEndArray();
        json.WriteBoolean("unique", index.Unique);
        json.WriteBoolean("primary", index.Primary);
    }

    private static void WriteText(Utf8JsonWriter json, string name, string? value) =>
        json.WriteString(name, value is null ? null : CellWriter.Shorten(value, 1_000));

    private static void WriteNumber(Utf8JsonWriter json, string name, long? value)
    {
        if (value is { } n) json.WriteNumber(name, n);
        else json.WriteNull(name);
    }
}
