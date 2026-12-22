using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace MeowQuery.Core.Tools;

/// <summary>FR-9.2.</summary>
public static class ErrorCodes
{
    public const string Validation = "VALIDATION_ERROR";
    public const string ReadOnlyViolation = "READONLY_VIOLATION";
    public const string Timeout = "TIMEOUT";
    public const string SourceUnavailable = "SOURCE_UNAVAILABLE";
    public const string Execution = "EXECUTION_ERROR";
    public const string Internal = "INTERNAL_ERROR";
}

/// <summary>A call's answer: the JSON envelope of FR-9.1, and whether it failed.</summary>
public sealed record ToolResponse(string Json, bool IsError)
{
    /// <summary>Quotes and non-ASCII text stay readable, which also costs fewer tokens. The result is never put in HTML.</summary>
    private static readonly JsonWriterOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static ToolResponse Error(string code, string message)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer, Options))
        {
            json.WriteStartObject();
            json.WriteBoolean("success", false);
            json.WriteString("error", message);
            json.WriteString("code", code);
            json.WriteEndObject();
        }
        return new ToolResponse(Encoding.UTF8.GetString(buffer.WrittenSpan), true);
    }
}
