using MeowQuery.Core.Sql;
using MeowQuery.Core.Tools;

namespace MeowQuery.Core.Connectors;

/// <param name="ReadOnly">Layer 2 applies. Layer 1 has already seen the statements.</param>
/// <param name="MaxRows">0 is no limit.</param>
public sealed record ExecuteRequest(IReadOnlyList<SqlStatement> Statements, bool ReadOnly, int MaxRows, int MaxResponseChars);

/// <summary>One source. Its connections open on first use, and a failed one is tried again by the next call (FR-1.4).
/// Failures are thrown: <see cref="ToolException"/> with a code, or the driver's own exception.</summary>
public interface IDbConnector
{
    Task<ToolResponse> ExecuteAsync(ExecuteRequest request, CancellationToken ct);

    Task<SearchResult> SearchAsync(SearchRequest request, CancellationToken ct);

    /// <summary>Connects, for --validate.</summary>
    Task CheckAsync(CancellationToken ct);
}
