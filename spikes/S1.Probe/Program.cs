// Spike S1 probe: usage `s1-probe <path to s1-server.exe>`. Hosts the server as MeowHub does (its own Process,
// StreamClientTransport, ClientInfo "MeowHub") and prints one block per question of plan.md M1.0 S1.
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

var server = Path.GetFullPath(args[0]);
Hosted.ServerArgs = args[1..];
Console.WriteLine($"server {Path.GetFileName(server)} {string.Join(' ', args[1..])}");
var journalNo = 0;
string NewJournal() => Path.Combine(Path.GetTempPath(), $"s1-journal-{Environment.ProcessId}-{journalNo++}.log");
var journalPath = NewJournal();
static string[] ReadJournal(string path)
{
    if (!File.Exists(path)) return [];
    using var r = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
    return r.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

// A. Time from process start to the initialize answer, 7 runs.
var times = new List<double>();
string? negotiated = null, serverName = null;
for (var i = 0; i < 7; i++)
{
    var sw = Stopwatch.StartNew();
    await using var h = await Hosted.StartAsync(server, journalPath);
    times.Add(sw.Elapsed.TotalMilliseconds);
    negotiated = h.Client.NegotiatedProtocolVersion;
    serverName = h.Client.ServerInfo?.Name;
}
times.Sort();
Console.WriteLine($"A. initialize answered after (ms, 7 runs, sorted): {string.Join(", ", times.Select(t => t.ToString("0")))}; median {times[3]:0}");
Console.WriteLine($"   negotiated protocol {negotiated}, server {serverName}");

// B. tools/list as listed, across two starts.
string ListJson(IList<McpClientTool> list) => JsonSerializer.Serialize(list.Select(t => t.ProtocolTool), McpJsonUtilities.DefaultOptions);
string first, second;
await using (var h = await Hosted.StartAsync(server, journalPath)) first = ListJson(await h.Client.ListToolsAsync());
await using (var h = await Hosted.StartAsync(server, journalPath)) second = ListJson(await h.Client.ListToolsAsync());
Console.WriteLine($"B. tools/list identical across starts: {first == second}");
Console.WriteLine($"   {first}");

// C. Cancellation: a 10 s call cancelled by the client after 1 s.
journalPath = NewJournal();
await using (var h = await Hosted.StartAsync(server, journalPath))
{
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
    var sw = Stopwatch.StartNew();
    try
    {
        await h.Client.CallToolAsync("sleep", new Dictionary<string, object?> { ["ms"] = 10_000 }, cancellationToken: cts.Token);
        Console.WriteLine("C. the call was not cancelled");
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine($"C. client side: cancelled after {sw.ElapsedMilliseconds} ms");
    }
    await Task.Delay(500);
    Console.WriteLine($"   server journal: {string.Join(" | ", ReadJournal(journalPath))}");
}

// I. Idle: stdin closed with no call running.
await StopCase("I. idle, stdin closed", disposeClientFirst: false, inFlight: false);
// D. MeowHub's stop: a 30 s call in flight, the client disposed, stdin closed, up to 2 s grace.
await StopCase("D. MeowHub stop (dispose client, close stdin)", disposeClientFirst: true);
// E. Only stdin closed, the client left as it is.
await StopCase("E. stdin closed only", disposeClientFirst: false);

// F. Raw protocol: a 2025-11-25 client, and every stdout line checked.
{
    using var p = Hosted.Raw(server, journalPath);
    var stdout = new List<string>();
    var reader = Task.Run(async () => { string? l; while ((l = await p.StandardOutput.ReadLineAsync()) is not null) lock (stdout) stdout.Add(l); });
    async Task Send(string json) { await p.StandardInput.WriteLineAsync(json); await p.StandardInput.FlushAsync(); }
    await Send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"raw","version":"1"}}}""");
    await Send("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
    await Send("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
    await Send("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"nope","arguments":{}}}""");
    await Task.Delay(1500);
    p.StandardInput.Close();
    p.WaitForExit(5000);
    await reader;
    var bad = stdout.Where(l => { try { return JsonNode.Parse(l)?["jsonrpc"]?.GetValue<string>() != "2.0"; } catch (JsonException) { return true; } }).ToList();
    var init = stdout.Select(l => JsonNode.Parse(l)).FirstOrDefault(n => n?["id"]?.GetValue<int>() == 1);
    Console.WriteLine($"F. 2025-11-25 client: server answered protocolVersion {init?["result"]?["protocolVersion"]}");
    Console.WriteLine($"   stdout lines {stdout.Count}, not JSON-RPC: {bad.Count}{(bad.Count > 0 ? " -> " + string.Join(" | ", bad) : "")}");
    var unknown = stdout.FirstOrDefault(l => l.Contains("\"id\":3"));
    Console.WriteLine($"   unknown tool answer: {unknown}");
}

// G. A config error: nothing on stdout, a reason on stderr, a non-zero exit.
{
    using var p = Hosted.Raw(server, journalPath, "--bad-config");
    var o = await p.StandardOutput.ReadToEndAsync();
    var e = await p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    Console.WriteLine($"G. bad config: exit {p.ExitCode}, stdout {o.Length} chars, stderr: {e.Trim()}");
}
return;

async Task StopCase(string label, bool disposeClientFirst, bool inFlight = true)
{
    journalPath = NewJournal();
    var h = await Hosted.StartAsync(server, journalPath);
    var call = inFlight ? h.Client.CallToolAsync("sleep", new Dictionary<string, object?> { ["ms"] = 30_000 }).AsTask() : Task.FromResult<CallToolResult>(new());
    await Task.Delay(500);
    var sw = Stopwatch.StartNew();
    if (disposeClientFirst) await h.Client.DisposeAsync();
    try { h.Process.StandardInput.Close(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
    var exited = h.Process.WaitForExit(2000);
    Console.WriteLine($"{label}: exited by itself {exited} after {sw.ElapsedMilliseconds} ms, code {(exited ? h.Process.ExitCode : -1)}");
    if (!exited) h.Process.Kill(entireProcessTree: true);
    try { await call; } catch (Exception ex) { Console.WriteLine($"   in-flight call ended with {ex.GetType().Name}"); }
    Console.WriteLine($"   server journal: {string.Join(" | ", ReadJournal(journalPath))}");
    Console.WriteLine($"   server stderr tail: {string.Join(" | ", h.Stderr.TakeLast(3))}");
    if (!disposeClientFirst) await h.Client.DisposeAsync();
    h.Process.Dispose();
}

sealed class Hosted : IAsyncDisposable
{
    public required Process Process { get; init; }
    public required McpClient Client { get; init; }
    public static string[] ServerArgs { get; set; } = [];
    public List<string> Stderr { get; } = [];

    public static Process Raw(string server, string journal, params string[] extra)
    {
        var info = new ProcessStartInfo(server)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var a in ServerArgs.Concat(extra)) info.ArgumentList.Add(a);
        info.Environment["SPIKE_JOURNAL"] = journal;
        return Process.Start(info)!;
    }

    public static async Task<Hosted> StartAsync(string server, string journal)
    {
        var p = Raw(server, journal);
        var stderr = new List<string>();
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderr) stderr.Add(e.Data); };
        p.BeginErrorReadLine();
        var client = await McpClient.CreateAsync(
            new StreamClientTransport(p.StandardInput.BaseStream, p.StandardOutput.BaseStream),
            new McpClientOptions { ClientInfo = new Implementation { Name = "MeowHub", Version = "0.0.0" } });
        var h = new Hosted { Process = p, Client = client };
        h.Stderr.AddRange(stderr);
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (h.Stderr) h.Stderr.Add(e.Data); };
        return h;
    }

    public async ValueTask DisposeAsync()
    {
        try { await Client.DisposeAsync(); } catch { }
        try { Process.StandardInput.Close(); } catch { }
        if (!Process.WaitForExit(3000)) Process.Kill(entireProcessTree: true);
        Process.Dispose();
    }
}
