using MeowQuery.Core.Configuration;
using MeowQuery.Core.Tools;

namespace MeowQuery.Core.Tests;

public sealed class ToolRegistryTests
{
    private static readonly string[] Bare = ["execute_sql", "search_objects", "explain_sql"];

    private static SourceConfig Source(string id, string? description = null, int? maxRows = null) =>
        new() { Id = id, Engine = DbEngine.PostgreSql, Host = "h", User = "u", Description = description, MaxRows = maxRows };

    private static MeowQueryConfig Config(ToolNameSuffix suffix, SourceConfig[] sources, params ToolConfig[] tools) => new()
    {
        Defaults = new DefaultsConfig(400, 40, 15), Sources = sources, Tools = tools, ToolNameSuffix = suffix, MaxResponseChars = 80_000,
        Masking = new MaskingConfig(), Audit = new AuditConfig(false, "", AuditRolling.Day, 1, 1, AuditSqlText.Full),
    };

    private static IEnumerable<string> Names(ToolRegistry registry) => registry.Tools.Select(t => t.Name);

    [Theory]
    [InlineData(ToolNameSuffix.Auto, false)]
    [InlineData(ToolNameSuffix.Never, false)]
    [InlineData(ToolNameSuffix.Always, true)]
    public void One_source(ToolNameSuffix suffix, bool suffixed) =>
        Assert.Equal(Bare.Select(n => suffixed ? n + "_b" : n), Names(new ToolRegistry(Config(suffix, [Source("b")]))));

    [Theory]
    [InlineData(ToolNameSuffix.Auto)]
    [InlineData(ToolNameSuffix.Always)]
    public void Two_sources_keep_the_config_order(ToolNameSuffix suffix) =>
        Assert.Equal([.. Bare.Select(n => n + "_b"), .. Bare.Select(n => n + "_a")], Names(new ToolRegistry(Config(suffix, [Source("b"), Source("a")]))));

    [Fact]
    public void Listed_tools_replace_the_defaults_of_their_source_only()
    {
        var registry = new ToolRegistry(Config(ToolNameSuffix.Auto, [Source("a", maxRows: 7), Source("b")],
            new ToolConfig("explain_sql", "a", true, null), new ToolConfig("execute_sql", "a", true, 5)));
        Assert.Equal(["execute_sql_a", "explain_sql_a", "execute_sql_b", "search_objects_b", "explain_sql_b"], Names(registry));
        Assert.Equal([5, 7, 400, 400, 400], registry.Tools.Select(t => t.MaxRows));
        Assert.Null(registry.Find("search_objects_a"));
        Assert.False(registry.Find("explain_sql_a")!.InputSchema.GetProperty("properties").TryGetProperty("analyze", out _));
        Assert.True(registry.Find("explain_sql_b")!.InputSchema.GetProperty("properties").TryGetProperty("analyze", out _));
    }

    /// <summary>So that the agent knows, and that MeowHub holds the change when masking is turned off.</summary>
    [Fact]
    public void The_description_says_that_data_is_masked()
    {
        var sources = new[] { Source("a", "Shop."), Source("b") };
        Assert.Equal(["Execute SQL on the a (postgres) database. Personal data is masked. Shop.", "Execute SQL on the b (postgres) database. Personal data is masked."], Descriptions(new() { Enabled = true, PiiViPreset = true }));
        Assert.Equal(["Execute SQL on the a (postgres) database. Shop.", "Execute SQL on the b (postgres) database. Personal data is masked."],
            Descriptions(new() { Enabled = true, Rules = [new("b.*.*.x", MaskingStrategy.Full, 0, 0)] }));
        Assert.DoesNotContain("masked", string.Concat(Descriptions(new() { PiiPreset = true })));

        IEnumerable<string> Descriptions(MaskingConfig masking) => new ToolRegistry(new MeowQueryConfig
        {
            Defaults = new DefaultsConfig(400, 40, 15), Sources = sources, Tools = [], ToolNameSuffix = ToolNameSuffix.Auto, MaxResponseChars = 80_000,
            Masking = masking, Audit = new AuditConfig(false, "", AuditRolling.Day, 1, 1, AuditSqlText.Full),
        }).Tools.Where(t => t.Kind == ToolKind.ExecuteSql).Select(t => t.Description);
    }

    [Fact]
    public void Hints_follow_read_only()
    {
        var config = Config(ToolNameSuffix.Auto, [Source("a")]);
        Assert.Equal([new(false, true, false), new(true, null, null), new(false, false, null)], new ToolRegistry(config).Tools.Select(t => t.Hints));
        var forced = new ToolRegistry(config, forceReadOnly: true).Tools;
        Assert.All(forced, t => Assert.True(t.ReadOnly && t.Hints.ReadOnly));
        Assert.Equal(false, forced[0].Hints.Destructive);
    }

    [Fact]
    public void A_long_source_description_is_cut_between_characters()
    {
        var text = new string('x', 199) + "🐱 and more";
        Assert.EndsWith(" database. " + new string('x', 199), new ToolRegistry(Config(ToolNameSuffix.Auto, [Source("a", text)])).Tools[0].Description);
    }
}
