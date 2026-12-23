using System.Text.Json;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Connectors;
using MeowQuery.Core.Masking;
using MeowQuery.Core.Results;
using MeowQuery.Core.Sql;

namespace MeowQuery.Core.Tools;

/// <summary>From a tool call to its source's connector: checks the arguments, then the SQL (layer 1), then runs it.</summary>
/// <param name="connect">Makes a source's connector, once, at its first call. Null: the engine or its authentication isn't built yet.</param>
public sealed class ToolDispatcher(MeowQueryConfig config, Func<SourceConfig, IDbConnector?> connect)
{
    private readonly MaskingEngine? _masking = MaskingEngine.For(config.Masking);

    private readonly Dictionary<string, Lazy<IDbConnector?>> _connectors =
        config.Sources.ToDictionary(s => s.Id, s => new Lazy<IDbConnector?>(() => connect(s)));

    public async Task<ToolResponse> CallAsync(ToolDefinition tool, IDictionary<string, JsonElement> arguments, CancellationToken ct)
    {
        var connector = Connector(tool.Source.Id) ?? throw new ToolException(ErrorCodes.Internal, NotBuilt(tool.Source));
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
            var plan = await connector.ExplainAsync(new ExplainRequest(statement, analyze), ct).ConfigureAwait(false);
            return ExplainFormatter.Format(tool.Source.Id, analyze, plan, config.MaxResponseChars);
        }
        if (arguments.Keys.FirstOrDefault(k => k != "sql") is { } unknown) throw new ToolException(ErrorCodes.Validation, $"Unknown argument '{unknown}'. Known: sql.");
        var statements = SqlScript.Parse(Sql(), dialect, tool.ReadOnly);
        return await connector.ExecuteAsync(new ExecuteRequest(statements, tool.ReadOnly, tool.MaxRows, config.MaxResponseChars, _masking), ct).ConfigureAwait(false);

        string Sql() => arguments.TryGetValue("sql", out var sql) && sql.ValueKind == JsonValueKind.String
            ? sql.GetString()!
            : throw new ToolException(ErrorCodes.Validation, "'sql' is required and must be a string.");
    }

    public IDbConnector? Connector(string sourceId) => _connectors[sourceId].Value;

    public static string NotBuilt(SourceConfig source) =>
        source.Engine == DbEngine.SqlServer ? $"Authentication '{source.Authentication.ToString().ToLowerInvariant()}' is not built yet." : $"{source.Engine.Name()} sources are not built yet.";
}
