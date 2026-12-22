using System.Text.Json;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Connectors;
using MeowQuery.Core.Results;
using MeowQuery.Core.Sql;

namespace MeowQuery.Core.Tools;

/// <summary>From a tool call to its source's connector: checks the arguments, then the SQL (layer 1), then runs it.</summary>
/// <param name="connect">Makes a source's connector, once, at its first call. Null: the engine or its authentication isn't built yet.</param>
public sealed class ToolDispatcher(MeowQueryConfig config, Func<SourceConfig, IDbConnector?> connect)
{
    private readonly Dictionary<string, Lazy<IDbConnector?>> _connectors =
        config.Sources.ToDictionary(s => s.Id, s => new Lazy<IDbConnector?>(() => connect(s)));

    public async Task<ToolResponse> CallAsync(ToolDefinition tool, IDictionary<string, JsonElement> arguments, CancellationToken ct)
    {
        if (tool.Kind == ToolKind.ExplainSql) throw new ToolException(ErrorCodes.Internal, $"'{tool.Name}' is not built yet.");
        var connector = Connector(tool.Source.Id) ?? throw new ToolException(ErrorCodes.Internal, NotBuilt(tool.Source));
        if (tool.Kind == ToolKind.SearchObjects)
        {
            var search = SearchRequest.From(arguments);
            return SearchFormatter.Format(tool.Source.Id, search, await connector.SearchAsync(search, ct).ConfigureAwait(false), config.MaxResponseChars);
        }
        if (arguments.Keys.FirstOrDefault(k => k != "sql") is { } unknown) throw new ToolException(ErrorCodes.Validation, $"Unknown argument '{unknown}'. Known: sql.");
        if (!arguments.TryGetValue("sql", out var sql) || sql.ValueKind != JsonValueKind.String) throw new ToolException(ErrorCodes.Validation, "'sql' is required and must be a string.");
        var statements = SqlScript.Parse(sql.GetString()!, SqlDialect.For(tool.Source.Engine), tool.ReadOnly);
        return await connector.ExecuteAsync(new ExecuteRequest(statements, tool.ReadOnly, tool.MaxRows, config.MaxResponseChars), ct).ConfigureAwait(false);
    }

    public IDbConnector? Connector(string sourceId) => _connectors[sourceId].Value;

    public static string NotBuilt(SourceConfig source) =>
        source.Engine == DbEngine.SqlServer ? $"Authentication '{source.Authentication.ToString().ToLowerInvariant()}' is not built yet." : $"{source.Engine.Name()} sources are not built yet.";
}
