using MeowQuery.Core.Masking;
using MeowQuery.Core.Sql;
using MeowQuery.Core.Tools;

namespace MeowQuery.Core.Connectors;

/// <param name="ReadOnly">Layer 2 applies. Layer 1 has already seen the statements.</param>
/// <param name="MaxRows">0 is no limit.</param>
/// <param name="Masking">Null: masking is off.</param>
/// <param name="Strict">Null: masking is off or best-effort.</param>
public sealed record ExecuteRequest(IReadOnlyList<SqlStatement> Statements, bool ReadOnly, int MaxRows, int MaxResponseChars, MaskingEngine? Masking, StrictMasking? Strict = null);

/// <param name="Statement">Checked by <see cref="SqlScript.ParseExplain"/>.</param>
/// <param name="Analyze">Run it in a transaction that is rolled back, for the actual plan. Only on a tool that is not read-only.</param>
/// <param name="Strict">A plan has row counts, which would answer a question about a masked value.</param>
public sealed record ExplainRequest(SqlStatement Statement, bool Analyze, StrictMasking? Strict = null);

/// <param name="Format">xml, json or text.</param>
/// <param name="Plans">As the engine wrote them, in order. SQL Server gives one per statement that ran, a trigger's included.</param>
/// <param name="Messages">PRINT output, NOTICEs.</param>
/// <param name="ElapsedMs">SQLite's actual plan has no run-time figures, so the run is timed.</param>
/// <param name="Rows">With <paramref name="ElapsedMs"/>: the rows returned, or changed by a write.</param>
public sealed record ExplainResult(string Format, IReadOnlyList<string> Plans, IReadOnlyList<string> Messages, double? ElapsedMs = null, long? Rows = null);

/// <summary>One source. Its connections open on first use, and a failed one is tried again by the next call (FR-1.4).
/// Failures are thrown: <see cref="ToolException"/> with a code, or the driver's own exception.</summary>
public interface IDbConnector
{
    Task<ToolResponse> ExecuteAsync(ExecuteRequest request, CancellationToken ct);

    /// <summary>An estimated plan, which runs nothing, or with <see cref="ExplainRequest.Analyze"/> an actual one, whose work is
    /// rolled back. Either way inside a transaction with the escape check of FR-4.1 where the engine needs one.</summary>
    Task<ExplainResult> ExplainAsync(ExplainRequest request, CancellationToken ct);

    Task<SearchResult> SearchAsync(SearchRequest request, CancellationToken ct);

    /// <summary>Connects, for --validate.</summary>
    Task CheckAsync(CancellationToken ct);

    /// <summary>Where the login may change data, in words ("the whole database"), for --validate. Null: nowhere that was found, or an
    /// engine without logins.</summary>
    Task<string?> WritableAsync(CancellationToken ct) => Task.FromResult<string?>(null);
}
