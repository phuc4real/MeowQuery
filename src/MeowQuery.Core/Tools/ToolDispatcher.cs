using System.Text.Json;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Connectors;
using MeowQuery.Core.Masking;
using MeowQuery.Core.Results;
using MeowQuery.Core.Sql;

namespace MeowQuery.Core.Tools;

/// <summary>From a tool call to its source's connector: checks the arguments, then the SQL (layer 1), then runs it.</summary>
/// <param name="connect">Makes a source's connector, once, at its first call.</param>
public sealed class ToolDispatcher(MeowQueryConfig config, Func<SourceConfig, IDbConnector> connect)
{
    private readonly MaskingEngine? _masking = MaskingEngine.For(config.Masking);

    private readonly Dictionary<string, Lazy<IDbConnector>> _connectors =
        config.Sources.ToDictionary(s => s.Id, s => new Lazy<IDbConnector>(() => connect(s)));

    public async Task<ToolResponse> CallAsync(ToolDefinition tool, IDictionary<string, JsonElement> arguments, CancellationToken ct)
    {
        var connector = Connector(tool.Source.Id);
        if (tool.Kind == ToolKind.SearchObjects)
        {
            var search = SearchRequest.From(arguments);
            return SearchFormatter.Format(tool.Source.Id, search, await connector.SearchAsync(search, ct).ConfigureAwait(false), config.MaxResponseChars, _masking);
        }
        var dialect = SqlDialect.For(tool.Source.Engine);
        if (tool.Kind == ToolKind.ExplainSql)
        {
            // A read-only tool lists no analyze, but a client may send it anyway.
            var known = tool.ReadOnly ? "sql" : "sql, analyze";
            if (arguments.Keys.FirstOrDefault(k => k is not ("sql" or "analyze")) is { } other) throw new ToolException(ErrorCodes.Validation, $"Unknown argument '{other}'. Known: {known}.");
            var analyze = arguments.TryGetValue("analyze", out var flag) && flag.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False or JsonValueKind.Null => false,
                _ => throw new ToolException(ErrorCodes.Validation, "'analyze' must be true or false."),
            };
            if (analyze && tool.ReadOnly)
                throw new ToolException(ErrorCodes.ReadOnlyViolation, $"'{tool.Name}' is read-only, so it gives estimated plans only: analyze would run the statement. Nothing was executed.");
            var statement = SqlScript.ParseExplain(Sql(), dialect);
            var guard = Strict([statement]);
            var plan = await GuardedAsync(guard, () => connector.ExplainAsync(new ExplainRequest(statement, analyze, guard), ct)).ConfigureAwait(false);
            if (guard is not null) plan = plan with { Messages = [.. plan.Messages.Select(guard.Redact)] };
            return ExplainFormatter.Format(tool.Source.Id, analyze, plan, config.MaxResponseChars);
        }
        if (arguments.Keys.FirstOrDefault(k => k != "sql") is { } unknown) throw new ToolException(ErrorCodes.Validation, $"Unknown argument '{unknown}'. Known: sql.");
        var statements = SqlScript.Parse(Sql(), dialect, tool.ReadOnly);
        var strict = Strict(statements);
        return await GuardedAsync(strict, () => connector.ExecuteAsync(new ExecuteRequest(statements, tool.ReadOnly, tool.MaxRows, config.MaxResponseChars, _masking, strict), ct)).ConfigureAwait(false);

        StrictMasking? Strict(IReadOnlyList<SqlStatement> all) => _masking is { Strict: true } ? new StrictMasking(_masking, tool.Source.Id, dialect, all) : null;

        string Sql() => arguments.TryGetValue("sql", out var sql) && sql.ValueKind == JsonValueKind.String
            ? sql.GetString()!
            : throw new ToolException(ErrorCodes.Validation, "'sql' is required and must be a string.");
    }

    /// <summary>A database's error can quote a value (FR-10.5). The driver's exception has it too, so it isn't kept.</summary>
    private static async Task<T> GuardedAsync<T>(StrictMasking? strict, Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (ToolException e) when (strict is not null && e.Code is ErrorCodes.Execution or ErrorCodes.SourceUnavailable)
        {
            throw new ToolException(e.Code, strict.Redact(e.Message));
        }
    }

    public IDbConnector Connector(string sourceId) => _connectors[sourceId].Value;
}
