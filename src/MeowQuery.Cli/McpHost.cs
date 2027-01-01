using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeowQuery.Core;
using MeowQuery.Core.Auditing;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace MeowQuery.Cli;

/// <summary>Runs one tool call. The token is cancelled by the client or by a stop.</summary>
internal delegate Task<ToolResponse> ToolExecutor(ToolDefinition tool, IDictionary<string, JsonElement> arguments, CancellationToken ct);

/// <summary>The MCP server over a pair of streams: tools exactly as the registry built them, and a stop that ends by itself
/// within a second of end of input (FR-6).</summary>
internal static class McpHost
{
    private static readonly TimeSpan StopGrace = TimeSpan.FromMilliseconds(500);

    public static async Task RunAsync(ToolRegistry registry, ToolExecutor execute, Redactor redactor, Stream input, Stream output, LogLevel logLevel, Action<ILogger>? onStart = null, AuditLogger? audit = null)
    {
        using var stop = new CancellationTokenSource();
        // A call that is slow to cancel is left behind after this, or the SDK would wait for it past the 1 s of FR-6.
        using var abandon = new CancellationTokenSource();
        using var grace = stop.Token.Register(() => abandon.CancelAfter(StopGrace));
        // Not the default builder: it reads appsettings.json from the working folder, which the client chooses.
        var builder = new HostApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        AddLogging(builder.Logging, logLevel);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(1));

        ILogger? log = null;
        var tools = registry.Tools.Select(ToProtocol).ToList();
        builder.Services
            .AddMcpServer(o => o.ServerInfo = new Implementation { Name = "MeowQuery", Version = AppInfo.Version })
            .WithStreamServerTransport(new EofSignalStream(input, stop.Cancel), output)
            .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = tools }))
            .WithCallToolHandler(async (context, callToken) =>
            {
                var name = context.Params?.Name ?? "";
                var tool = registry.Find(name);
                var arguments = context.Params?.Arguments ?? new Dictionary<string, JsonElement>();
                var started = DateTimeOffset.UtcNow;
                var watch = Stopwatch.GetTimestamp();
                if (tool is null)
                {
                    Audit(ErrorCodes.Validation, null);
                    throw new McpProtocolException($"Unknown tool: '{name}'", McpErrorCode.InvalidParams);
                }
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(callToken, stop.Token);
                var response = await CallAsync(execute, tool, arguments, log!, redactor, linked.Token, abandon.Token).ConfigureAwait(false);
                Audit(response.Code, response.Stats);
                return new CallToolResult { Content = [new TextContentBlock { Text = response.Json }], IsError = response.IsError };

                void Audit(string? code, CallStats? stats) => audit?.ToolCall(new AuditedCall(
                    started, Stopwatch.GetElapsedTime(watch), context.JsonRpcRequest.Id.ToString(), context.Server.ClientInfo?.Name, context.Server.ClientInfo?.Version,
                    EndClient(context.Params?.Meta), CallId(context.Params?.Meta), name, tool, Text(arguments, "sql"),
                    tool?.Kind == ToolKind.ExplainSql ? arguments.TryGetValue("analyze", out var analyze) && analyze.ValueKind == JsonValueKind.True : null, code, stats));
            });

        using var host = builder.Build();
        log = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MeowQuery");
        onStart?.Invoke(log);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        // Ctrl+C and SIGTERM end the running calls too.
        using var stopping = lifetime.ApplicationStopping.Register(stop.Cancel);
        // Input can end while the host still starts, and a stop asked for before "started" makes the start throw.
        using var started = lifetime.ApplicationStarted.Register(() => stop.Token.Register(lifetime.StopApplication));
        await host.StartAsync().ConfigureAwait(false);
        await host.WaitForShutdownAsync().ConfigureAwait(false);
    }

    /// <summary>Every log line goes to stderr. The SDK writes whole messages (SQL, rows) at Trace, so its category never goes
    /// below Warning (MH-11).</summary>
    public static void AddLogging(ILoggingBuilder logging, LogLevel level)
    {
        var quiet = level > LogLevel.Warning ? level : LogLevel.Warning;
        logging.SetMinimumLevel(level);
        logging.AddFilter("ModelContextProtocol", quiet);
        logging.AddFilter("Microsoft", quiet);
        logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.ColorBehavior = LoggerColorBehavior.Disabled;
        });
        logging.Services.Configure<ConsoleLoggerOptions>(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
    }

    /// <summary>Never throws: the SDK would log the stack trace of a cancelled call.</summary>
    private static async Task<ToolResponse> CallAsync(
        ToolExecutor execute, ToolDefinition tool, IDictionary<string, JsonElement> arguments, ILogger log, Redactor redactor, CancellationToken ct, CancellationToken abandon)
    {
        try
        {
            // On the pool: a driver may block while it cancels.
            return await Task.Run(() => execute(tool, arguments, ct), CancellationToken.None).WaitAsync(abandon).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ToolResponse.Error(ErrorCodes.Internal, "The call was cancelled.");
        }
        catch (Exception e)
        {
            var response = ToolResponse.From(e, redactor);
            // Only the type: a message may hold SQL text, data or a connection string.
            if (e is not (ToolException or DbException or TimeoutException)) log.LogError("Call to {Tool} failed unexpectedly: {Type}", tool.Name, e.GetType().FullName);
            return response;
        }
    }

    /// <summary>The client behind a gateway such as MeowHub, as that client names itself (FR-12.1).</summary>
    private static string? EndClient(JsonObject? meta) => Text(meta, "meowhub/client");

    /// <summary>The id of the call in Claude Code's transcript. A gateway passes it on under the same key (FR-12.1).</summary>
    private static string? CallId(JsonObject? meta) => Text(meta, "claudecode/toolUseId");

    private static string? Text(JsonObject? meta, string key)
    {
        try
        {
            return meta?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return null; // Half a surrogate pair, or a key that is there twice.
        }
    }

    private static string? Text(IDictionary<string, JsonElement> arguments, string name)
    {
        try
        {
            return arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (InvalidOperationException)
        {
            return null; // Half a surrogate pair. The call fails on it too.
        }
    }

    private static Tool ToProtocol(ToolDefinition tool) => new()
    {
        Name = tool.Name,
        Description = tool.Description,
        InputSchema = tool.InputSchema,
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = tool.Hints.ReadOnly,
            DestructiveHint = tool.Hints.Destructive,
            OpenWorldHint = tool.Hints.OpenWorld,
        },
    };
}
