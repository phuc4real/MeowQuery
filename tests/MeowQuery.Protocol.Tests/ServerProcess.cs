using System.Diagnostics;
using System.Text;

namespace MeowQuery.Protocol.Tests;

/// <summary>MeowQuery as a host runs it: its own process, with plain JSON-RPC lines over its pipes.</summary>
internal sealed class ServerProcess : IDisposable
{
    public const string Initialize =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""";
    public const string Initialized = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";
    public const string ListTools = """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""";

    private readonly Task<string> _stderr;

    public ServerProcess(string[] args, params (string Key, string Value)[] env)
    {
        var utf8 = new UTF8Encoding(false);
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "meowquery.exe" : "meowquery"), args)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8,
        };
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("MEOWQUERY", StringComparison.OrdinalIgnoreCase)).ToList()) info.Environment.Remove(key);
        // On, as it is for a user, but never in the user's own audit log.
        info.Environment["MEOWQUERY__Audit__Directory"] = AuditDirectory;
        foreach (var (key, value) in env) info.Environment[key] = value;
        Process = Process.Start(info)!;
        _stderr = Process.StandardError.ReadToEndAsync();
    }

    public Process Process { get; }

    public string AuditDirectory { get; } = Path.Combine(Path.GetTempPath(), "meowquery-tests-" + Guid.NewGuid().ToString("N"));

    /// <summary>What the audit log holds now. The server may still have it open.</summary>
    public string Audit()
    {
        if (!Directory.Exists(AuditDirectory)) return "";
        return string.Concat(Directory.GetFiles(AuditDirectory).Order(StringComparer.Ordinal).Select(Read));

        static string Read(string path)
        {
            if (OperatingSystem.IsWindows())
            {
                using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                return reader.ReadToEnd();
            }
            // On Unix .NET asks for the lock that the server holds, whatever the share. Other programs don't.
            using var cat = Process.Start(new ProcessStartInfo("cat", [path]) { RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 })!;
            var text = cat.StandardOutput.ReadToEnd();
            cat.WaitForExit();
            return text;
        }
    }

    public Task SendAsync(string line) => Process.StandardInput.WriteAsync(line + "\n");

    public async Task<string> ReadLineAsync()
    {
        await Process.StandardInput.FlushAsync();
        return await Process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)) ?? throw new EndOfStreamException(await _stderr);
    }

    public async Task<string> AskAsync(string line)
    {
        await SendAsync(line);
        return await ReadLineAsync();
    }

    /// <summary>Closes stdin and waits for the process to end by itself.</summary>
    public async Task<(int Code, TimeSpan Took, string Stdout, string Stderr)> CloseAsync()
    {
        var watch = Stopwatch.StartNew();
        Process.StandardInput.Close();
        var stdout = await Process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(20));
        await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        return (Process.ExitCode, watch.Elapsed, stdout, await _stderr);
    }

    public void Dispose()
    {
        if (!Process.HasExited) Process.Kill(entireProcessTree: true);
        Process.WaitForExit(5_000);
        Process.Dispose();
        try
        {
            if (Directory.Exists(AuditDirectory)) Directory.Delete(AuditDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Left in the temporary folder.
        }
    }
}
