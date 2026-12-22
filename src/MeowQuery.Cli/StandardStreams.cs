#pragma warning disable RS0030 // The one place that may touch System.Console.
namespace MeowQuery.Cli;

internal static class StandardStreams
{
    public static Stream OpenInput() => Console.OpenStandardInput();

    /// <summary>For the MCP transport only.</summary>
    public static Stream OpenOutput() => Console.OpenStandardOutput();

    public static TextWriter Error => Console.Error;
}
