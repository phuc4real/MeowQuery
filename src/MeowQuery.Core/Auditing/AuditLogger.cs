using System.Buffers;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Sql;
using MeowQuery.Core.Tools;

namespace MeowQuery.Core.Auditing;

/// <summary>One finished call of a tool. What the client says of itself is for the log only.</summary>
/// <param name="CallId">The client's own id of the call. Any text: one that isn't an id is logged as null.</param>
/// <param name="Tool">Null when there is no tool of that name.</param>
/// <param name="Sql">As the client sent it. Null when it sent none.</param>
public sealed record AuditedCall(
    DateTimeOffset Started, TimeSpan Duration, string CorrelationId, string? ClientName, string? ClientVersion, string? EndClient, string? CallId,
    string Name, ToolDefinition? Tool, string? Sql, bool? Analyze, string? ErrorCode, CallStats? Stats);

/// <summary>The audit log (FR-11): one JSON line per event, written by one writer behind a queue. It never holds up or fails a call:
/// an event that can't be queued or written is counted, and a warning says so.</summary>
public sealed class AuditLogger
{
    /// <summary>For text that the client chooses.</summary>
    private const int MaxName = 100;
    private const int MaxCallId = 128;
    private const int MaxMasked = 1_000;
    private static readonly TimeSpan WarnEvery = TimeSpan.FromMinutes(1);
    private static readonly string OsUser = $"{Environment.UserDomainName}\\{Environment.UserName}";

    private readonly AuditConfig _config;
    private readonly string _version;
    private readonly Redactor _redactor;
    private readonly Action<string> _warn;
    private readonly Channel<(string Type, DateTimeOffset At, Action<Utf8JsonWriter> Fields)> _queue;
    private readonly Task _writer;
    private readonly Lock _warning = new();
    private long _dropped;
    private long _warnedAt;

    private AuditLogger(AuditConfig config, string version, Redactor redactor, Action<string> warn, int capacity)
    {
        (_config, _version, _redactor, _warn) = (config, version, redactor, warn);
        // Wait, so that TryWrite says no when it is full. The Drop modes would say yes.
        _queue = Channel.CreateBounded<(string, DateTimeOffset, Action<Utf8JsonWriter>)>(new BoundedChannelOptions(capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        _writer = Task.Run(WriteAsync);
    }

    /// <summary>Null when the audit log is off.</summary>
    /// <param name="version">MeowQuery's.</param>
    /// <param name="warn">For stderr. Called at most once a minute.</param>
    public static AuditLogger? For(AuditConfig config, string version, Redactor redactor, Action<string> warn, int capacity = 10_000) =>
        config.Enabled ? new AuditLogger(config, version, redactor, warn, capacity) : null;

    /// <summary>Events lost so far.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    public void Startup(IReadOnlyList<SourceConfig> sources) => Add("startup", DateTimeOffset.UtcNow, json =>
    {
        json.WriteStartArray("sources");
        foreach (var source in sources)
        {
            json.WriteStartObject();
            json.WriteString("id", source.Id);
            json.WriteString("engine", source.Engine.Name());
            var principal = DbPrincipal(source);
            json.WriteString("authentication", source.Engine == DbEngine.SqlServer ? principal!.Split(':')[0] : source.Engine == DbEngine.PostgreSql ? "password" : null);
            json.WriteString("dbPrincipal", principal);
            json.WriteEndObject();
        }
        json.WriteEndArray();
    });

    public void Shutdown() => Add("shutdown", DateTimeOffset.UtcNow, json => json.WriteNumber("droppedEvents", Dropped));

    /// <param name="errors">As shown on stderr, so without secrets.</param>
    public void ConfigError(IReadOnlyList<string> errors) => Add("config_error", DateTimeOffset.UtcNow, json =>
    {
        json.WriteStartArray("errors");
        foreach (var error in errors) json.WriteStringValue(_redactor.Redact(error));
        json.WriteEndArray();
    });

    public void ToolCall(AuditedCall call) => Add("tool_call", call.Started, json =>
    {
        json.WriteString("correlationId", Cut(call.CorrelationId));
        json.WriteString("dbPrincipal", call.Tool is null ? null : DbPrincipal(call.Tool.Source));
        if (call.ClientName is null) json.WriteNull("clientInfo");
        else
        {
            json.WriteStartObject("clientInfo");
            json.WriteString("name", Cut(call.ClientName));
            json.WriteString("version", Cut(call.ClientVersion));
            json.WriteEndObject();
        }
        json.WriteString("endClient", Cut(call.EndClient));
        json.WriteString("callId", IsCallId(call.CallId) ? call.CallId : null);
        json.WriteString("tool", Cut(call.Name));
        json.WriteString("source", call.Tool?.Source.Id);
        if (call.Tool is null) json.WriteNull("readOnly"); else json.WriteBoolean("readOnly", call.Tool.ReadOnly);
        if (call.Analyze is { } analyze) json.WriteBoolean("analyze", analyze); else json.WriteNull("analyze");
        json.WriteString("statementHash", call.Sql is null ? null : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(call.Sql))));
        json.WriteString("sqlText", SqlText(call) is { } text ? _redactor.Redact(text) : null);
        json.WriteString("outcome", call.ErrorCode switch
        {
            null => "success",
            ErrorCodes.ReadOnlyViolation or ErrorCodes.MaskingViolation => "blocked:" + call.ErrorCode,
            _ => "error:" + call.ErrorCode,
        });
        Number("rowsReturned", call.Stats?.RowsReturned);
        Number("rowsAffected", call.Stats?.RowsAffected);
        json.WriteBoolean("truncated", call.Stats?.Truncated ?? false);
        json.WriteStartArray("maskedColumns");
        foreach (var column in (call.Stats?.MaskedColumns ?? []).Take(MaxMasked)) json.WriteStringValue(column);
        json.WriteEndArray();
        json.WriteNumber("durationMs", (long)call.Duration.TotalMilliseconds);

        void Number(string name, int? value)
        {
            if (value is { } v) json.WriteNumber(name, v); else json.WriteNull(name);
        }
    });

    /// <summary>Null when the values in it can't be told from the rest, as in SQL with an open quote. The hash is there in any case.</summary>
    private string? SqlText(AuditedCall call) => call.Sql is null ? null : _config.SqlText switch
    {
        AuditSqlText.Full => call.Sql,
        AuditSqlText.RedactLiterals when call.Tool is not null => SqlRedaction.WithoutLiterals(call.Sql, SqlDialect.For(call.Tool.Source.Engine)),
        _ => null,
    };

    /// <summary>Writes what is queued and stops. What a slow disk hasn't taken by the limit is lost.</summary>
    public async Task CompleteAsync(TimeSpan limit)
    {
        _queue.Writer.TryComplete();
        try
        {
            await _writer.WaitAsync(limit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _warn($"The audit log was still being written after {limit.TotalMilliseconds:0} ms, so its last events may be missing.");
        }
    }

    private void Add(string type, DateTimeOffset at, Action<Utf8JsonWriter> fields)
    {
        if (!_queue.Writer.TryWrite((type, at, fields))) Drop("its queue is full");
    }

    private async Task WriteAsync()
    {
        using var file = new AuditFile(_config.Directory, _config.Rolling, _config.MaxFileSizeMB * 1024L * 1024, _config.RetainedFileCount);
        var line = new ArrayBufferWriter<byte>();
        await foreach (var (type, at, fields) in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                line.Clear();
                using (var json = new Utf8JsonWriter(line, ToolResponse.Options))
                {
                    json.WriteStartObject();
                    json.WriteString("timestamp", at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
                    // Version 7 sorts by time, as a ULID does.
                    json.WriteString("eventId", Guid.CreateVersion7(at).ToString("N"));
                    json.WriteString("eventType", type);
                    json.WriteString("principal", "os:" + OsUser);
                    fields(json);
                    json.WriteString("serverVersion", _version);
                    json.WriteEndObject();
                }
                line.Write("\n"u8);
                file.Append(line.WrittenSpan);
            }
            catch (Exception e)
            {
                Drop(e is IOException or UnauthorizedAccessException ? e.Message : e.GetType().Name);
            }
        }
    }

    private void Drop(string why)
    {
        var dropped = Interlocked.Increment(ref _dropped);
        lock (_warning)
        {
            if (_warnedAt != 0 && Stopwatch.GetElapsedTime(_warnedAt) < WarnEvery) return;
            _warnedAt = Stopwatch.GetTimestamp();
        }
        _warn($"The audit log can't be written: {why}. Events lost so far: {dropped}. Tool calls go on.");
    }

    /// <summary>The account that a source connects as, without a secret.</summary>
    private static string? DbPrincipal(SourceConfig source)
    {
        var user = source.User ?? UserOf(source.ConnectionString);
        return source.Engine switch
        {
            DbEngine.PostgreSql => user is null ? null : $"pg:{user}",
            DbEngine.SqlServer when source.Authentication == SqlServerAuth.Ntlm => $"ntlm:{source.Domain}\\{user}",
            DbEngine.SqlServer when source.Authentication == SqlServerAuth.EntraDefault => Entra("entra-default"),
            DbEngine.SqlServer when source.Authentication == SqlServerAuth.EntraServicePrincipal => Entra("entra-service-principal"),
            DbEngine.SqlServer when source.Authentication == SqlServerAuth.EntraManagedIdentity => Entra("entra-managed-identity"),
            DbEngine.SqlServer when EntraIn(source.ConnectionString) => Entra("entra"),
            // A connection string without a user can only mean Windows authentication.
            DbEngine.SqlServer when source.Authentication == SqlServerAuth.Integrated || user is null => "integrated:" + OsUser,
            DbEngine.SqlServer => $"sql:{user}",
            _ => null,
        };

        // Which account the token is of is known to Entra only.
        string Entra(string mode) => user is null ? mode : $"{mode}:{user}";
    }

    private static bool EntraIn(string? connectionString) => connectionString is not null
        && new DbConnectionStringBuilder { ConnectionString = connectionString }.TryGetValue("Authentication", out var value) && value is string mode && mode.Replace(" ", "", StringComparison.Ordinal).StartsWith("ActiveDirectory", StringComparison.OrdinalIgnoreCase);

    private static string? UserOf(string? connectionString)
    {
        if (connectionString is null) return null;
        var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        return new[] { "User ID", "UserID", "UID", "User", "User Name", "Username" }.Select(k => builder.TryGetValue(k, out var value) ? value as string : null).FirstOrDefault(v => v is not null);
    }

    /// <summary>Never cut: nothing can be found by part of an id.</summary>
    private static bool IsCallId(string? text) => text is { Length: > 0 and <= MaxCallId } && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static string? Cut(string? text) => text is null || text.Length <= MaxName ? text : text[..(char.IsHighSurrogate(text[MaxName - 1]) ? MaxName - 1 : MaxName)];
}
