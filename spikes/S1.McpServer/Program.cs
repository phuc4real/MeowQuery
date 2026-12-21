// Spike S1: custom tools/list and tools/call handlers, cancellation, graceful stop on stdin EOF, stdout purity.
// Every log line goes to stderr. A "journal" file (SPIKE_JOURNAL) stands in for the audit: one line per event, flushed.
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

var startedAt = Stopwatch.GetTimestamp();
var journalPath = Environment.GetEnvironmentVariable("SPIKE_JOURNAL");
var journal = journalPath is null ? null : new StreamWriter(new FileStream(journalPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
void Journal(string line)
{
    lock (args) journal?.WriteLine($"{DateTimeOffset.UtcNow:HH:mm:ss.fff} {line}");
}

if (args.Contains("--bad-config"))
{
    // A config error: the reason on stderr, nothing on stdout, a non-zero exit.
    Console.Error.WriteLine("config error: Sources[0].Id 'Dev.PG' does not match ^[a-z0-9]+(?:[-_][a-z0-9]+)*$");
    return 2;
}

// Tools as MeowQuery would build them from config: exact names, order, schemas and annotations.
static Tool MakeTool(string name, string description, string schema, ToolAnnotations annotations) => new()
{
    Name = name,
    Description = description,
    InputSchema = JsonDocument.Parse(schema).RootElement.Clone(),
    Annotations = annotations,
};
Tool[] tools =
[
    MakeTool("execute_sql_dev_pg", "Execute SQL on the dev_pg (postgres) database.",
        """{"type":"object","properties":{"sql":{"type":"string","description":"SQL statement(s), ';'-separated"}},"required":["sql"]}""",
        new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = true, OpenWorldHint = false }),
    MakeTool("search_objects_dev_pg", "Search database objects. Start with detail_level=names, then drill down.",
        """{"type":"object","properties":{"object_type":{"type":"string","enum":["schema","table","view","column","procedure","function","index"]},"limit":{"type":"integer","minimum":1,"maximum":1000}},"required":["object_type"]}""",
        new ToolAnnotations { ReadOnlyHint = true }),
    MakeTool("sleep", "Waits for ms milliseconds, as a long query would.",
        """{"type":"object","properties":{"ms":{"type":"integer"}},"required":["ms"]}""",
        new ToolAnnotations { ReadOnlyHint = true }),
];

// --eof-stop: stdin is read through EofSignalStream; at end of input the stop token is cancelled (every call's token is
// linked to it) and the host is asked to stop. Without it, the SDK's own stdio transport is used as is.
var eofStop = args.Contains("--eof-stop");
using var stopping = new CancellationTokenSource();
IHostApplicationLifetime? lifetimeRef = null;
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Information);
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(1));
var mcp = builder.Services.AddMcpServer(o => o.ServerInfo = new Implementation { Name = "s1-server", Version = "0.0.1" });
if (eofStop)
{
    var stdin = new EofSignalStream(Console.OpenStandardInput(), () =>
    {
        Journal("stdin.eof");
        Console.Error.WriteLine("stdin reached end of input: stopping");
        stopping.Cancel();
        lifetimeRef?.StopApplication();
    });
    mcp.WithStreamServerTransport(stdin, Console.OpenStandardOutput());
}
else
{
    mcp.WithStdioServerTransport();
}
mcp
    .WithListToolsHandler((ctx, ct) => ValueTask.FromResult(new ListToolsResult { Tools = tools }))
    .WithCallToolHandler(async (ctx, callCt) =>
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(callCt, stopping.Token);
        var ct = linked.Token;
        var name = ctx.Params?.Name ?? "";
        Journal($"call.start {name}");
        if (name == "sleep")
        {
            var ms = ctx.Params!.Arguments!["ms"].GetInt32();
            var sw = Stopwatch.StartNew();
            try
            {
                await Task.Delay(ms, ct);
            }
            catch (OperationCanceledException)
            {
                Journal($"call.cancelled {name} after {sw.ElapsedMilliseconds} ms");
                Console.Error.WriteLine($"sleep cancelled after {sw.ElapsedMilliseconds} ms");
                throw;
            }
            Journal($"call.done {name}");
            return new CallToolResult { Content = [new TextContentBlock { Text = $"slept {ms} ms" }] };
        }
        Journal($"call.error {name}");
        return new CallToolResult { Content = [new TextContentBlock { Text = """{"success":false,"code":"VALIDATION_ERROR"}""" }], IsError = true };
    });

var app = builder.Build();
var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
lifetimeRef = lifetime;
lifetime.ApplicationStarted.Register(() =>
    Console.Error.WriteLine($"started in {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:0} ms (since Main)"));
lifetime.ApplicationStopping.Register(() =>
{
    Journal("stopping");
    Console.Error.WriteLine("stopping");
});
await app.RunAsync();
Journal("stopped");
journal?.Dispose();
Console.Error.WriteLine("exit 0");
return 0;

/// <summary>Passes reads through, and calls <c>onEof</c> once when a read returns 0 bytes (end of input).</summary>
sealed class EofSignalStream(Stream inner, Action onEof) : Stream
{
    private int _signalled;

    private int Seen(int n)
    {
        if (n == 0 && Interlocked.Exchange(ref _signalled, 1) == 0) onEof();
        return n;
    }

    public override int Read(byte[] buffer, int offset, int count) => Seen(inner.Read(buffer, offset, count));
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => Seen(await inner.ReadAsync(buffer, ct));
    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Seen(await inner.ReadAsync(buffer.AsMemory(offset, count), ct));
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
}
