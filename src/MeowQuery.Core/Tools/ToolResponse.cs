using System.Buffers;
using System.Data.Common;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Results;

namespace MeowQuery.Core.Tools;

/// <param name="RowsReturned">Of every result set together. Null when the tool returns no rows.</param>
/// <param name="RowsAffected">Of every statement that says how many. Null when none did.</param>
public sealed record CallStats(int? RowsReturned, int? RowsAffected, bool Truncated, IReadOnlyList<string> MaskedColumns);

/// <summary>A call's answer: the JSON envelope of FR-9.1, and whether it failed.</summary>
public sealed record ToolResponse(string Json, bool IsError)
{
    /// <summary>For the audit log. Null for an error.</summary>
    public CallStats? Stats { get; init; }

    /// <summary>Null for a success.</summary>
    public string? Code { get; init; }

    /// <summary>Quotes and non-ASCII text stay readable, which also costs fewer tokens. The result is never put in HTML.</summary>
    internal static readonly JsonWriterOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The one mapping from a failure to an answer (FR-9.2). Connectors throw <see cref="ToolException"/> for what only
    /// they can tell apart, such as a failed connection.</summary>
    public static ToolResponse From(Exception failure, Redactor redactor)
    {
        return failure switch
        {
            ToolException e => Error(e.Code, Text(e)),
            TimeoutException => Error(ErrorCodes.Timeout, "The call timed out."),
            DbException e => Error(ErrorCodes.Execution, Text(e)),
            _ => Error(ErrorCodes.Internal, "Unexpected error. MeowQuery's log (stderr) names it."),
        };

        string Text(Exception e) => CellWriter.Shorten(redactor.Redact(e.Message));
    }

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
        return new ToolResponse(Encoding.UTF8.GetString(buffer.WrittenSpan), true) { Code = code };
    }
}
