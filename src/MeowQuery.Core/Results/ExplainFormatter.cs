using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeowQuery.Core.Connectors;
using MeowQuery.Core.Tools;

namespace MeowQuery.Core.Results;

/// <summary>The answer of <c>explain_sql</c> (PRD §7.3). The plan is whole up to the size cap, which the 4,000-character cell cap
/// doesn't touch. Above it a JSON plan loses its last nodes, deepest first, so it stays valid JSON; an XML or text plan is cut as text
/// (FR-2.5). A JSON plan goes in as JSON, not as a string of it: escaping every quote would cost tokens for nothing.</summary>
public static class ExplainFormatter
{
    /// <summary>Where a cut node's parent counts what it lost.</summary>
    public const string OmittedKey = "Plans Omitted";

    /// <summary>For "messages_left_out".</summary>
    private const int Reserve = 40;

    public static ToolResponse Format(string sourceId, bool analyze, ExplainResult result, int maxChars)
    {
        var json = result.Format == "json";
        var room = maxChars - Reserve - Envelope("\"\"", truncated: true, "", 0).Length + 2;
        var (plan, truncated) = json ? FitJson(result.Plans, room) : FitText(string.Join('\n', result.Plans), room);

        var messages = new StringBuilder();
        var left = 0;
        var used = Envelope(plan, truncated, "", 0).Length;
        foreach (var message in result.Messages)
        {
            var entry = Json(j => j.WriteStringValue(CellWriter.Shorten(message)));
            if (used + messages.Length + entry.Length + 1 > maxChars - Reserve)
            {
                left++;
                continue;
            }
            if (messages.Length > 0) messages.Append(',');
            messages.Append(entry);
        }
        return new ToolResponse(Envelope(plan, truncated, messages.ToString(), left), false) { Stats = new CallStats(null, null, truncated, []) };

        string Envelope(string planJson, bool truncated, string messagesJson, int leftOut)
        {
            var text = new StringBuilder("{\"success\":true,\"data\":{\"source_id\":").Append(Json(j => j.WriteStringValue(sourceId)))
                .Append(",\"analyze\":").Append(analyze ? "true" : "false")
                .Append(",\"format\":\"").Append(result.Format).Append('"')
                .Append(",\"plan\":").Append(planJson)
                .Append(",\"elapsed_ms\":").Append(Number(result.ElapsedMs is { } ms ? Math.Round(ms, 3) : null)).Append(",\"rows\":").Append(Number(result.Rows))
                .Append(",\"truncated\":").Append(truncated ? "true,\"truncated_reason\":\"size\"" : "false")
                .Append(",\"messages\":[").Append(messagesJson).Append(']');
            if (leftOut > 0) text.Append(",\"messages_left_out\":").Append(leftOut);
            return text.Append("}}").ToString();
        }
    }

    private static string Number(IFormattable? value) => value?.ToString(null, System.Globalization.CultureInfo.InvariantCulture) ?? "null";

    /// <summary>The longest start of the text whose JSON string fits.</summary>
    internal static (string Json, bool Truncated) FitText(string text, int room)
    {
        var whole = JsonString(text);
        if (whole.Length <= room) return (whole, false);
        // Each character takes 1 to 6 in JSON, so the answer is between room / 6 and room.
        int low = 0, high = Math.Min(text.Length, room);
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (JsonString(text[..Cut(mid)]).Length <= room) low = mid;
            else high = mid - 1;
        }
        return (JsonString(text[..Cut(low)]), true);

        // Not between the two halves of a surrogate pair.
        int Cut(int n) => n > 0 && char.IsHighSurrogate(text[n - 1]) ? n - 1 : n;
    }

    /// <summary>Takes away the last node of the last branch, again and again, until the plan fits. Each parent counts what it lost.</summary>
    internal static (string Json, bool Truncated) FitJson(IReadOnlyList<string> plans, int room)
    {
        // PostgreSQL writes [{"Plan": …}]. Several plans make one list.
        var nodes = plans.Select(p => JsonNode.Parse(p)!).ToList();
        JsonNode root = nodes.Count == 1 ? nodes[0] : new JsonArray([.. nodes.SelectMany(n => n is JsonArray a ? a.Select(e => e?.DeepClone()) : [n])]);
        var text = Write(root);
        if (text.Length <= room) return (text, false);
        var length = text.Length;
        while (true)
        {
            if (Leaf(root) is not var (parent, children)) break;
            var leaf = children[^1]!;
            length -= Write(leaf).Length + 1;
            children.RemoveAt(children.Count - 1);
            var omitted = parent[OmittedKey]?.GetValue<int>() ?? 0;
            parent[OmittedKey] = omitted + 1;
            if (omitted == 0) length += OmittedKey.Length + 6;
            if (length > room) continue;
            text = Write(root);
            if (text.Length <= room) return (text, true);
            length = text.Length;
        }
        // One node bigger than the cap, which no real plan has: the text, cut, still tells something.
        return FitText(Write(root), room);
    }

    /// <summary>The deepest node at the end of the last plan, and the list that holds it. Null when only top nodes are left.</summary>
    private static (JsonObject Parent, JsonArray Children)? Leaf(JsonNode root)
    {
        List<JsonObject> tops = root is JsonArray list
            ? [.. list.OfType<JsonObject>().Select(n => n["Plan"]).OfType<JsonObject>()]
            : root is JsonObject one ? [one["Plan"] as JsonObject ?? one] : [];
        for (var t = tops.Count - 1; t >= 0; t--)
        {
            JsonObject? parent = null;
            var node = tops[t];
            while (node["Plans"] is JsonArray { Count: > 0 } children && children[^1] is JsonObject child)
            {
                parent = node;
                node = child;
            }
            if (parent is not null) return (parent, (JsonArray)parent["Plans"]!);
        }
        return null;
    }

    private static string JsonString(string text) => Json(j => j.WriteStringValue(text));

    private static string Json(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer, ToolResponse.Options)) write(json);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string Write(JsonNode node) => Json(j => node.WriteTo(j));
}
