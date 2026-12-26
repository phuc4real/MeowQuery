using MeowQuery.Core.Sql;
using MeowQuery.Tests;

namespace MeowQuery.Core.Tests;

public sealed class SqlTests
{
    public static TheoryData<string, bool, string> Corpus()
    {
        var data = new TheoryData<string, bool, string>();
        foreach (var engine in new[] { "sqlserver", "postgres", "sqlite" })
            foreach (var (allowed, line) in CorpusFile.Read(engine)) data.Add(engine, allowed, line);
        return data;
    }

    [Theory]
    [MemberData(nameof(Corpus))]
    public void Read_only_tools_take_only_what_is_allowed(string engine, bool allowed, string line)
    {
        var dialect = engine switch { "sqlserver" => SqlDialect.TSql, "postgres" => SqlDialect.PostgreSql, _ => SqlDialect.Sqlite };
        var failure = Record.Exception(() => SqlScript.Parse(CorpusFile.Unescape(line), dialect, readOnly: true));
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
    // A ';' inside brackets separates nothing at the top level (spike D9).
    [InlineData("CREATE RULE r AS ON INSERT TO t DO ALSO (INSERT INTO log VALUES (1); UPDATE c SET n = 1); SELECT 3", "CREATE RULE r AS ON INSERT TO t DO ALSO (INSERT INTO log VALUES (1); UPDATE c SET n = 1)|SELECT 3")]
    public void Postgres_statements(string sql, string expected) => Assert.Equal(expected.Split('|'), Split(sql, SqlDialect.PostgreSql));

    [Theory]
    [InlineData("SELECT [a]; SELECT `b;c`; SELECT '\\'", "SELECT [a]|SELECT `b;c`|SELECT '\\'")]
    [InlineData("SELECT 1 /* /* */; SELECT 2 --\r;\n; SELECT 3", "SELECT 1|SELECT 2|SELECT 3")]
    [InlineData("CREATE TEMP TRIGGER x AFTER INSERT ON t BEGIN SELECT CASE 1 WHEN 1 THEN 2 END; DELETE FROM u; END; SELECT 3", "CREATE TEMP TRIGGER x AFTER INSERT ON t BEGIN SELECT CASE 1 WHEN 1 THEN 2 END; DELETE FROM u; END|SELECT 3")]
    [InlineData("BEGIN; DELETE FROM t; END; SELECT 1", "BEGIN|DELETE FROM t|END|SELECT 1")]
    public void Sqlite_statements(string sql, string expected) => Assert.Equal(expected.Split('|'), Split(sql, SqlDialect.Sqlite));

    [Theory]
    [InlineData("SELECT 1\nGO", "SELECT 1")]
    [InlineData("GO\nSELECT 1\nGO\nGO\n", "SELECT 1")]
    [InlineData("SELECT 1\r\n  go  -- done\r\nSELECT 2; SELECT 3", "SELECT 1|SELECT 2|SELECT 3")]
    [InlineData("SELECT 1;\nGo /* x */\nSELECT 2", "SELECT 1|SELECT 2")]
    [InlineData("DECLARE @x int = 1; SELECT @x\nGO\nSELECT 2; SELECT 3", "DECLARE @x int = 1; SELECT @x|SELECT 2|SELECT 3")]
    [InlineData("CREATE PROC p AS SELECT 1; SELECT 2;\nGO\nEXEC p", "CREATE PROC p AS SELECT 1; SELECT 2|EXEC p")]
    [InlineData("SELECT 1 AS go", "SELECT 1 AS go")]
    [InlineData("SELECT 'a\nGO\nb'", "SELECT 'a\nGO\nb'")]
    [InlineData("/*\nGO\n*/ SELECT 1", "SELECT 1")]
    [InlineData("SELECT [\nGO\n]", "SELECT [\nGO\n]")]
    [InlineData("SELECT\ngo\n, b FROM t", "SELECT|, b FROM t")] // A column alone on its line: sqlcmd cuts there too.
    public void A_go_line_ends_a_batch(string sql, string expected) => Assert.Equal(expected.Split('|'), Split(sql, SqlDialect.TSql));

    [Theory]
    [InlineData("GO 5", "count")]
    [InlineData("SELECT 1\nGO 2 -- twice\nSELECT 2", "count")]
    [InlineData("SELECT 1\nGO;", "alone")]
    [InlineData("GO", "no statement")]
    public void Go_with_anything_else_is_refused(string sql, string because)
    {
        var failure = Assert.Throws<ToolException>(() => SqlScript.Parse(sql, SqlDialect.TSql, readOnly: false));
        Assert.Equal(ErrorCodes.Validation, failure.Code);
        Assert.Contains(because, failure.Message);
    }

    [Fact]
    public void Go_is_only_for_sql_server() => Assert.Equal(["SELECT 1\nGO\n"[..^1]], Split("SELECT 1\nGO\n", SqlDialect.PostgreSql));

    [Fact]
    public void A_write_after_go_is_refused_on_a_read_only_tool() =>
        Assert.Equal(ErrorCodes.ReadOnlyViolation, Assert.Throws<ToolException>(() => SqlScript.Parse("SELECT 1\nGO\nDELETE t", SqlDialect.TSql, readOnly: true)).Code);

    [Theory]
    [InlineData("")]
    [InlineData(" ; -- x")]
    [InlineData("SELECT 'x")]
    public void Sql_without_a_statement_or_an_end_is_refused(string sql) =>
        Assert.Equal(ErrorCodes.Validation, Assert.Throws<ToolException>(() => SqlScript.Parse(sql, SqlDialect.TSql, readOnly: false)).Code);

    // A pragma that changes SQLite itself is refused for every tool, and its name can be a string (spike C7).
    [Theory]
    [InlineData("PRAGMA 'hard_heap_limit' = 1")]
    [InlineData("PRAGMA \"hard_heap_limit\" = 1")]
    [InlineData("PRAGMA hard_heap_limit = 1")]
    [InlineData("PRAGMA soft_heap_limit = 1")]
    public void A_process_pragma_is_refused_even_as_a_string(string sql)
    {
        var failure = Assert.Throws<ToolException>(() => SqlScript.Parse(sql, SqlDialect.Sqlite, readOnly: false));
        Assert.Equal(ErrorCodes.Validation, failure.Code);
        Assert.Contains("changes MeowQuery itself", failure.Message);
    }

    /// <summary>Whatever comes in, the lexer ends, its tokens are in order, and a hidden write is not let through.</summary>
    [Fact]
    public void Random_sql_never_breaks_the_parser()
    {
        string[] parts = ["'", "\"", "[", "]", "--", "/*", "*/", "$$", "$a$", "$", "E'", "\\", "\n", "\r", ";", "(", ")", "1", "1e", "0x", ".", "BEGIN", "END", "CASE", "SELECT", "WITH", "INSERT", "a", "é", "NEXT VALUE FOR s", "sp_help", "EXEC", "EXPLAIN", "ANALYZE", "DELETE", "FROM", ",", "=", "@x", "N", "\ud83d", "\0", " ", "&", "U"];
        var random = new Random(20261222);
        for (var n = 0; n < 40_000; n++)
        {
            var sql = string.Concat(Enumerable.Range(0, random.Next(1, 14)).Select(_ => parts[random.Next(parts.Length)]));
            foreach (var dialect in new[] { SqlDialect.TSql, SqlDialect.PostgreSql, SqlDialect.Sqlite })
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
                            Assert.False(readOnly && !dialect.IsPostgres && token.Is("INSERT") && !statements.Any(s => s.Tokens[0].Is("EXPLAIN")), sql);
                        }
                    }
                    catch (ToolException) { }
        }
    }
}
