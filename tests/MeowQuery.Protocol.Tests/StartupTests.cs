using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MeowQuery.Protocol.Tests;

/// <summary>Runs alone, after the parallel tests: with a dozen other processes starting, the time says nothing.</summary>
[CollectionDefinition(nameof(StartupTests), DisableParallelization = true)]
public sealed class StartupCollection;

[Collection(nameof(StartupTests))]
public sealed class StartupTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Starts_within_a_second_and_lists_tools_with_the_database_down()
    {
        var took = new List<double>();
        var lists = new List<string>();
        for (var i = 0; i < 3 || (i < 10 && took.Min() > 1000); i++)
        {
            var watch = Stopwatch.StartNew();
            using var server = new ServerProcess(["--dsn", ProcessTests.Unreachable]);
            var answer = ProcessTests.Result(await server.AskAsync(ServerProcess.Initialize));
            took.Add(watch.Elapsed.TotalMilliseconds);
            Assert.Equal("MeowQuery", (string?)answer["serverInfo"]!["name"]);
            await server.SendAsync(ServerProcess.Initialized);
            lists.Add(ProcessTests.Result(await server.AskAsync(ServerProcess.ListTools))["tools"]!.ToJsonString());
        }
        output.WriteLine($"initialize answered after {string.Join(", ", took.Select(t => $"{t:0} ms"))}");
        Assert.Equal(["execute_sql", "search_objects", "explain_sql"], JsonNode.Parse(lists[0])!.AsArray().Select(t => (string)t!["name"]!));
        Assert.Single(lists.Distinct());
        // The best start counts: others pay for a cold disk, the virus scanner, or the integration tests' containers.
        Assert.True(took.Min() <= 1000, $"{took.Min():0} ms");
    }
}
