using System.Globalization;
using System.Text.RegularExpressions;
using MeowQuery.Core.Sql;

namespace MeowQuery.Core.Tests;

public sealed partial class SqlTests
{
    public static TheoryData<string, bool, string> Corpus()
    {
        var data = new TheoryData<string, bool, string>();
        foreach (var engine in new[] { "sqlserver", "postgres" })
            foreach (var line in File.ReadLines(Path.Combine(ConfigTests.RepoRoot(), "tests", "corpus", engine + ".txt")))
                if (line.Length > 2 && line[0] is '+' or '-') data.Add(engine, line[0] == '+', line[2..]);
        return data;
    }

    private static string Unescape(string text) => Escape().Replace(text, m => m.Value[1] switch
    {
        'n' => "\n", 'r' => "\r", 't' => "\t", '0' => "\0", '\\' => "\\",
        _ => ((char)int.Parse(m.Value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString(),
    });

    [GeneratedRegex(@"\\(n|r|t|0|\\|u[0-9A-Fa-f]{4})")]
    private static partial Regex Escape();

    [Theory]
    [MemberData(nameof(Corpus))]
    public void Read_only_tools_take_only_what_is_allowed(string engine, bool allowed, string line)
    {
        var dialect = engine == "sqlserver" ? SqlDialect.TSql : SqlDialect.PostgreSql;
        var failure = Record.Exception(() => SqlScript.Parse(Unescape(line), dialect, readOnly: true));
        if (allowed) Assert.Null(failure);
        else Assert.Contains(Assert.IsType<ToolException>(failure).Code, new[] { ErrorCodes.ReadOnlyViolation, ErrorCodes.Validation });
    }

    private static string[] Split(string sql, SqlDialect dialect) => SqlScript.Parse(sql, dialect, readOnly: false).Select(s => s.Text).ToArray();

    [Theory]
    [InlineData("SELECT 1; SELECT 2;", "SELECT 1|SELECT 2")]
    [InlineData(" ;; SELECT 1 -- a;b\n; /* ; */ SELECT ';' ", "SELECT 1|SELECT ';'")]
    [InlineData("SELECT [a;b], \"c;d\", N'e;f'; SELECT 2", "SELECT [a;b], \"c;d\", N'e;f'|SELECT 2")]
    [InlineData("DECLARE @x int = 1; SELECT @x; SELECT 2", "DECLARE @x int = 1; SELECT @x; SELECT 2")]
    [InlineData("BEGIN TRAN; INSERT t VALUES (1); COMMIT", "BEGIN TRAN|INSERT t VALUES (1)|COMMIT")]
    [InlineData("BEGIN SELECT CASE WHEN 1=1 THEN 1 END; SELECT 2; END; SELECT 3", "BEGIN SELECT CASE WHEN 1=1 THEN 1 END; SELECT 2; END|SELECT 3")]
    [InlineData("IF 1=1 SELECT 1; ELSE SELECT 2; SELECT 3", "IF 1=1 SELECT 1; ELSE SELECT 2|SELECT 3")]
    [InlineData("CREATE OR ALTER PROC p AS SELECT 1; SELECT 2", "CREATE OR ALTER PROC p AS SELECT 1; SELECT 2")]
    [InlineData("SELECT 1; BEGIN", "SELECT 1|BEGIN")]
    [InlineData("SET NOCOUNT ON\nDECLARE @x int = 1; INSERT t VALUES (9); SELECT @x", "SET NOCOUNT ON\nDECLARE @x int = 1; INSERT t VALUES (9); SELECT @x")]
    [InlineData("SELECT 0; SET NOCOUNT ON DECLARE @x int; SELECT @x", "SELECT 0|SET NOCOUNT ON DECLARE @x int; SELECT @x")]
    [InlineData("SET NOCOUNT ON IF 1=1 SELECT 1; ELSE SELECT 2; SELECT 3", "SET NOCOUNT ON IF 1=1 SELECT 1; ELSE SELECT 2|SELECT 3")]
    public void Sql_server_statements(string sql, string expected) => Assert.Equal(expected.Split('|'), Split(sql, SqlDialect.TSql));

    [Theory]
    [InlineData("SELECT $a$;$$;$a$; SELECT E'\\';'", "SELECT $a$;$$;$a$|SELECT E'\\';'")]
    [InlineData("SELECT ';' /* /* ; */ ; */; SELECT \"a;b\"", "SELECT ';'|SELECT \"a;b\"")]
    [InlineData("CREATE FUNCTION f() RETURNS int BEGIN ATOMIC SELECT 1; SELECT 2; END; SELECT 3", "CREATE FUNCTION f() RETURNS int BEGIN ATOMIC SELECT 1; SELECT 2; END|SELECT 3")]
    [InlineData("SELECT 1 AS begin; SELECT 2", "SELECT 1 AS begin|SELECT 2")]
    public void Postgres_statements(string sql, string expected) => Assert.Equal(expected.Split('|'), Split(sql, SqlDialect.PostgreSql));

    [Theory]
    [InlineData("SELECT 1\nGO", true)]
    [InlineData("SELECT 1\r\n  go  -- done\r\nSELECT 2", true)]
    [InlineData("GO 5", true)]
    [InlineData("SELECT 1\nGO;", true)]
    [InlineData("SELECT 1 AS go", false)]
    [InlineData("SELECT 'a\nGO\nb'", false)]
    [InlineData("/*\nGO\n*/ SELECT 1", false)]
    [InlineData("SELECT\ngo\n, b FROM t", true)] // A column alone on its line: refused, as sqlcmd would cut there.
    public void A_go_line_is_refused_on_every_tool(string sql, bool refused)
    {
        var failure = Record.Exception(() => SqlScript.Parse(sql, SqlDialect.TSql, readOnly: false)) as ToolException;
        Assert.Equal(refused ? ErrorCodes.Validation : null, failure?.Code);
        if (refused) Assert.Contains("v1.1", failure!.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ; -- x")]
    [InlineData("SELECT 'x")]
    public void Sql_without_a_statement_or_an_end_is_refused(string sql) =>
        Assert.Equal(ErrorCodes.Validation, Assert.Throws<ToolException>(() => SqlScript.Parse(sql, SqlDialect.TSql, readOnly: false)).Code);

    /// <summary>Whatever comes in, the lexer ends, its tokens are in order, and a hidden write is not let through.</summary>
    [Fact]
    public void Random_sql_never_breaks_the_parser()
    {
        string[] parts = ["'", "\"", "[", "]", "--", "/*", "*/", "$$", "$a$", "$", "E'", "\\", "\n", "\r", ";", "(", ")", "1", "1e", "0x", ".", "BEGIN", "END", "CASE", "SELECT", "WITH", "INSERT", "a", "é", "NEXT VALUE FOR s", "sp_help", "EXEC", "EXPLAIN", "ANALYZE", "DELETE", "FROM", ",", "=", "@x", "N", "\ud83d", "\0", " ", "&", "U"];
        var random = new Random(20261222);
        for (var n = 0; n < 40_000; n++)
        {
            var sql = string.Concat(Enumerable.Range(0, random.Next(1, 14)).Select(_ => parts[random.Next(parts.Length)]));
            foreach (var dialect in new[] { SqlDialect.TSql, SqlDialect.PostgreSql })
                foreach (var readOnly in new[] { false, true })
                    try
                    {
                        var end = 0;
                        var statements = SqlScript.Parse(sql, dialect, readOnly);
                        if (readOnly)
                            foreach (var tokens in statements.Select(s => s.Tokens))
                                for (var i = 0; i + 1 < tokens.Count; i++)
                                {
                                    Assert.False(dialect.IsTSql && tokens[i].Is("NEXT") && tokens[i + 1].Is("VALUE"), sql);
                                    Assert.False(!dialect.IsTSql && tokens[0].Is("WITH") && tokens[i].Is("DELETE") && tokens[i + 1].Is("FROM"), sql);
                                }
                        foreach (var token in statements.SelectMany(s => s.Tokens))
                        {
                            Assert.True(token.Start >= end && token.End > token.Start, sql);
                            end = token.End;
                            Assert.False(readOnly && dialect.IsTSql && token.Is("INSERT"), sql);
                        }
                    }
                    catch (ToolException) { }
        }
    }
}
