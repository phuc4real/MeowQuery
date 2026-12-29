using System.Buffers;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using MeowQuery.Core.Masking;
using MeowQuery.Core.Tools;

namespace MeowQuery.Core.Results;

/// <summary>Builds the answer of one <c>execute_sql</c> call (FR-9.1) while its rows arrive, and never lets it pass the size cap:
/// each piece is measured before it is added, so the JSON is always whole (FR-4.4).</summary>
public sealed class ResultFormatter
{
    private const int MaxSqlEcho = 500;

    /// <summary>For the end of a statement and of the answer.</summary>
    private const int Reserve = 200;

    private readonly int _maxChars;
    private readonly int _maxRows;
    private readonly StringBuilder _statements = new();
    private readonly StringBuilder _messages = new();
    private readonly string _head;
    private int _pending;
    private int _statementsLeftOut;
    private int _messagesLeftOut;
    private readonly string _sourceId;
    private readonly MaskingEngine? _masking;
    private readonly SortedSet<string> _masked = new(StringComparer.Ordinal);
    private int? _returned;
    private int? _affected;
    private bool _truncated;

    /// <param name="maxRows">0 is no limit.</param>
    /// <param name="masking">Null: masking is off.</param>
    public ResultFormatter(string sourceId, int maxRows, int maxChars, MaskingEngine? masking)
    {
        _sourceId = sourceId;
        _masking = masking;
        _maxChars = maxChars;
        _maxRows = maxRows;
        _head = $$"""{"success":true,"data":{"source_id":{{Json(j => j.WriteStringValue(sourceId))}},"statements":[""";
    }

    /// <summary>Counts the result set being read too: a message can arrive between its rows.</summary>
    private int Room => _maxChars - Reserve - _head.Length - _statements.Length - _messages.Length - _pending;

    /// <summary>Adds one result set, reading no more rows than it needs. When it returns true rows were left unread, and the
    /// caller cancels the command or reads past them.</summary>
    /// <param name="read">Reads a column of the current row. Default: <see cref="CellWriter.Read"/>.</param>
    /// <param name="origins">Where each column comes from, for masking. Null for a column whose origin could not be read, which is
    /// then masked whole. Without the list, columns are matched by name.</param>
    /// <param name="strict">What strict masking found in the SQL. It comes first: it sees through a UNION, where an origin is of
    /// one part only.</param>
    public async Task<bool> AddRowsAsync(string sql, DbDataReader reader, CancellationToken ct, Func<int, object?>? read = null, IReadOnlyList<IReadOnlyList<ColumnOrigin>?>? origins = null, ResultMasks? strict = null)
    {
        var known = _masking is null ? null : strict?.Next(Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList(), _masking.Unknown);
        var masks = Enumerable.Range(0, reader.FieldCount).Select(MaskOf).ToArray();
        var types = masks.Select((m, i) => m is null ? "" : reader.GetDataTypeName(i)).ToArray();
        var names = ColumnNames(reader);
        var entry = new StringBuilder(Json(j =>
        {
            j.WriteStartObject();
            j.WriteString("sql", CellWriter.Shorten(sql, MaxSqlEcho));
            j.WriteStartArray("columns");
            foreach (var name in names) j.WriteStringValue(name);
            j.WriteEndArray();
            if (masks.Any(m => m is not null))
            {
                // Or the agent would take *** for the data, and a masked null for a real one.
                j.WriteStartArray("masked");
                for (var i = 0; i < masks.Length; i++) if (masks[i] is not null) j.WriteStringValue(names[i]);
                j.WriteEndArray();
            }
            j.WriteEndObject();
        }));
        entry.Length--;
        entry.Append(",\"rows\":[");

        var rows = 0;
        string? reason = null;
        if (entry.Length > Room)
        {
            // Not even the column names fit.
            entry.Clear().Append("{\"columns\":[],\"rows\":[");
            reason = "size";
        }
        _pending = entry.Length;
        while (reason is null && await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (_maxRows > 0 && rows == _maxRows)
            {
                reason = "max_rows";
                break;
            }
            var row = Json(j =>
            {
                j.WriteStartArray();
                for (var i = 0; i < reader.FieldCount; i++) CellWriter.Write(j, Cell(i));
                j.WriteEndArray();
            });
            if (row.Length + 1 > Room)
            {
                reason = "size";
                break;
            }
            if (rows++ > 0) entry.Append(',');
            entry.Append(row);
            _pending = entry.Length;
        }
        _pending = 0;
        entry.Append("],\"count\":").Append(rows).Append(",\"truncated\":").Append(reason is null ? "false" : "true");
        if (reason is not null) entry.Append(",\"truncated_reason\":\"").Append(reason).Append('"');
        AddStatement(entry.Append('}').ToString());
        _returned = (_returned ?? 0) + rows;
        _truncated |= reason is not null;
        return reason is not null;

        object? Cell(int i)
        {
            var value = read is null ? CellWriter.Read(reader, i) : read(i);
            return masks[i] is { } mask ? mask.Apply(value, types[i]) : value;
        }

        ColumnMask? MaskOf(int i)
        {
            if (_masking is null) return null;
            var name = reader.GetName(i);
            var mask = known?[i] ?? (origins is not null && origins[i] is null ? _masking.Unknown(name) : _masking.Find(_sourceId, name, origins?[i] ?? []));
            if (mask is not null) _masked.Add(mask.Column);
            return mask;
        }
    }

    /// <summary>A statement that returned no result set.</summary>
    /// <param name="affected">Null when the engine doesn't say, as for DDL.</param>
    public void AddAffected(string sql, int? affected)
    {
        if (affected is { } more) _affected = (_affected ?? 0) + more;
        AddStatement(Json(j =>
        {
            j.WriteStartObject();
            j.WriteString("sql", CellWriter.Shorten(sql, MaxSqlEcho));
            j.WriteStartArray("columns");
            j.WriteEndArray();
            j.WriteStartArray("rows");
            j.WriteEndArray();
            if (affected is { } n) j.WriteNumber("count", n);
            else j.WriteNull("count");
            j.WriteBoolean("truncated", false);
            j.WriteEndObject();
        }));
    }

    /// <summary>The rows a write changed, for the audit, when it also returned rows (INSERT … OUTPUT) so no count entry was added (D7).</summary>
    public void RecordAffected(int affected) => _affected = (_affected ?? 0) + affected;

    /// <summary>PRINT output, a NOTICE.</summary>
    public void AddMessage(string text)
    {
        var message = Json(j => j.WriteStringValue(CellWriter.Shorten(text)));
        if (message.Length + 1 > Room)
        {
            _messagesLeftOut++;
            return;
        }
        if (_messages.Length > 0) _messages.Append(',');
        _messages.Append(message);
    }

    public ToolResponse Complete()
    {
        var answer = new StringBuilder(_head).Append(_statements).Append("],\"messages\":[").Append(_messages).Append(']');
        if (_statementsLeftOut > 0) answer.Append(",\"statements_left_out\":").Append(_statementsLeftOut);
        if (_messagesLeftOut > 0) answer.Append(",\"messages_left_out\":").Append(_messagesLeftOut);
        return new ToolResponse(answer.Append("}}").ToString(), false)
        {
            Stats = new CallStats(_returned, _affected, _truncated || _statementsLeftOut > 0, [.. _masked]),
        };
    }

    private void AddStatement(string entry)
    {
        // The end of the entry comes out of the reserve only once, so it is checked again here for the next statements.
        if (entry.Length + 1 > Room + Reserve / 2)
        {
            _statementsLeftOut++;
            return;
        }
        if (_statements.Length > 0) _statements.Append(',');
        _statements.Append(entry);
    }

    /// <summary>Unnamed columns get their position; a repeated name gets _1, _2 (FR-2.3).</summary>
    private static List<string> ColumnNames(DbDataReader reader)
    {
        var names = Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetName(i) is { Length: > 0 } name ? name : $"column_{i + 1}").ToList();
        var taken = new HashSet<string>(names, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < names.Count; i++)
        {
            if (seen.Add(names[i])) continue;
            var n = 1;
            while (!taken.Add($"{names[i]}_{n}")) n++;
            names[i] = $"{names[i]}_{n}";
        }
        return names;
    }

    private static string Json(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer, ToolResponse.Options)) write(json);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
