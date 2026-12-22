namespace MeowQuery.Core;

/// <summary>A failure with its code (FR-9.2) and a message written for the agent: no secret, no stack trace.</summary>
public sealed class ToolException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}
