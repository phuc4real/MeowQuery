using System.Diagnostics;
using System.IO.Pipelines;
using MeowQuery.Cli;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Tools;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MeowQuery.Protocol.Tests;

/// <summary>The host in-process with a call that never ends by itself, since no real tool runs long yet.</summary>
public sealed class StopTests
{
    private readonly TaskCompletionSource _running = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task<ToolResponse> Hang(ToolDefinition tool, IDictionary<string, System.Text.Json.JsonElement> arguments, CancellationToken ct)
    {
        _running.TrySetResult();
        try { await Task.Delay(Timeout.Infinite, ct); }
        finally { _cancelled.TrySetResult(); }
        throw new UnreachableException();
    }

    private (Task Host, Pipe Input, Pipe Output) Start(ToolExecutor execute)
    {
        var config = ConfigLoader.Load(new ConfigInput(new Dictionary<string, string>(), Dsn: "postgres://u@h")).Config!;
        Pipe input = new(), output = new();
        var host = McpHost.RunAsync(new ToolRegistry(config), execute, new Redactor(config.Sources), input.Reader.AsStream(), output.Writer.AsStream(), LogLevel.Warning);
        return (host, input, output);
    }

    private static Task<McpClient> ConnectAsync(Pipe input, Pipe output) => McpClient.CreateAsync(
        new StreamClientTransport(input.Writer.AsStream(), output.Reader.AsStream()),
        new McpClientOptions { ClientInfo = new Implementation { Name = "MeowHub", Version = "0" } });

    [Fact]
    public async Task End_of_input_cancels_the_running_call_and_stops_within_a_second()
    {
        var (host, input, output) = Start(Hang);
        var client = await ConnectAsync(input, output);
        var call = client.CallToolAsync("execute_sql", new Dictionary<string, object?> { ["sql"] = "x" }).AsTask();
        await _running.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var watch = Stopwatch.StartNew();
        await input.Writer.CompleteAsync();
        await _cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), watch.Elapsed.ToString());
        _ = call.ContinueWith(t => t.Exception, TaskScheduler.Default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_call_that_ignores_its_token_does_not_hold_up_the_stop(bool blocksItsThread)
    {
        var (host, input, output) = Start(async (_, _, _) =>
        {
            _running.TrySetResult();
            if (blocksItsThread) Thread.Sleep(4000);
            else await Task.Delay(4000);
            return new ToolResponse("{}", false);
        });
        var client = await ConnectAsync(input, output);
        _ = client.CallToolAsync("execute_sql", new Dictionary<string, object?>()).AsTask().ContinueWith(t => t.Exception, TaskScheduler.Default);
        await _running.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var watch = Stopwatch.StartNew();
        await input.Writer.CompleteAsync();
        await host.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task End_of_input_before_the_first_message_stops_too()
    {
        var (host, input, _) = Start(Hang);
        await input.Writer.CompleteAsync();
        await host.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_cancelled_call_reaches_the_tool_and_the_server_goes_on()
    {
        var (host, input, output) = Start(Hang);
        var client = await ConnectAsync(input, output);
        using var cts = new CancellationTokenSource();
        var call = client.CallToolAsync("execute_sql", new Dictionary<string, object?> { ["sql"] = "x" }, cancellationToken: cts.Token).AsTask();
        await _running.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        await _cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(3, (await client.ListToolsAsync()).Count);
        await input.Writer.CompleteAsync();
        await host.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task An_unexpected_error_does_not_show_its_message()
    {
        var (host, input, output) = Start((_, _, _) => throw new InvalidOperationException("Password=x"));
        var client = await ConnectAsync(input, output);
        var result = await client.CallToolAsync("execute_sql", new Dictionary<string, object?>());
        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Contains("INTERNAL_ERROR", text);
        Assert.DoesNotContain("Password", text);
        await input.Writer.CompleteAsync();
        await host.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
