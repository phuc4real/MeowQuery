using System.Diagnostics;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Masking;
using MeowQuery.Core.Sql;
using MeowQuery.Tests;

namespace MeowQuery.Core.Tests;

/// <summary>FR-10.5 without a database: the reader on a catalog written down here. The integration tests run the same corpus on the engines.</summary>
public sealed class StrictMaskingTests
{
    private static readonly string[] People = ["id", "email", "phone", "ssn", "full_name", "date_of_birth", "street_address", "ip_address", "card_number", "notes", "total"];

    private static SqlDialect Dialect(string engine) => engine switch { "sqlserver" => SqlDialect.TSql, "postgres" => SqlDialect.PostgreSql, _ => SqlDialect.Sqlite };

    private static DbRelation Table(string name, params string[] columns) => new("s", name, [.. columns.Select(c => new DbColumn(c))]);

    private static DbRelation View(string name, string sql, params string[] columns) => Table(name, columns) with { IsView = true, Definition = $"CREATE VIEW {name} AS {sql}" };

    private static MaskedDatabase Database(string engine, DbCatalog? catalog = null, params string[] exclude)
    {
        var masking = MaskingEngine.For(new MaskingConfig
        {
            Enabled = true, PiiPreset = true, Exclude = exclude,
            Rules = [new MaskingRule("db.s.people.notes", MaskingStrategy.Full, 0, 0), new MaskingRule("db.s.folder.notes", MaskingStrategy.Full, 0, 0)],
        })!;
        return masking.Database("db", Dialect(engine), catalog ?? new DbCatalog(
        [
            Table("people", People), Table("stock", "id", "label", "notes"), Table("folder", "id", "notes"),
            Table("people_part", "id", "notes") with { Bases = [("s", "folder")] },
            new("s", "contacts", [new("id"), new("email"), new("norm", "upper(email)")]),
            new("s", "folk", []) { IsSynonym = true, Bases = [("s", "people")] },
            new("s", "found", [new("email"), new("found", Hidden: true), new("rank", Hidden: true)]),
            Table("found_content", "id", "c0") with { IsShadow = true, Bases = [("s", "found")] },
            View("people_view", "SELECT id, ssn, ssn AS hidden FROM people", "id", "ssn", "hidden"),
            View("v_upper", "SELECT id, UPPER(email) AS mail FROM people WHERE email LIKE 'j%'", "id", "mail"),
            View("v_nested", "SELECT u.id, u.mail FROM v_upper u", "id", "mail"),
            View("v_star", "SELECT * FROM people", People),
            View("v_count", "SELECT s.id, (SELECT COUNT(*) FROM people p WHERE p.email LIKE 'j%') AS n FROM stock s", "id", "n"),
            View("v_clean", "SELECT id, label FROM stock", "id", "label"),
        ],
        [
            new("s", "plus_one", "CREATE FUNCTION plus_one(@n int) RETURNS int AS BEGIN RETURN @n + 1 END"),
            new("s", "get_mail", "CREATE FUNCTION get_mail(@id int) AS SELECT email FROM people"), new("s", "get_mail_too", "CREATE FUNCTION get_mail_too() AS SELECT dbo.get_mail(1)"),
            new("s", "mails", "CREATE FUNCTION mails() AS SELECT email FROM people"), new("s", "get_people", "CREATE PROCEDURE get_people AS SELECT 1 FROM people"),
            new("s", "dynamic_people", "CREATE PROCEDURE dynamic_people AS EXEC('x')"), new("s", "dynamic_mail", "CREATE FUNCTION dynamic_mail() AS $$ BEGIN EXECUTE 'x'; END $$"),
            new("s", "initials", "CREATE FUNCTION initials(p people)"), new("s", "clean_people", "CREATE PROCEDURE clean_people AS SELECT id FROM stock"),
        ])
        { Elsewhere = ["master"] });
    }

    private static string? Refused(MaskedDatabase database, string engine, string sql)
    {
        try
        {
            foreach (var statement in SqlScript.Parse(sql, Dialect(engine), readOnly: false)) database.Check(statement);
            return null;
        }
        catch (ToolException e) when (e.Code == ErrorCodes.MaskingViolation)
        {
            return e.Message;
        }
    }

    public static TheoryData<string, char, string> Corpus()
    {
        var data = new TheoryData<string, char, string>();
        foreach (var engine in new[] { "sqlserver", "postgres", "sqlite" })
            foreach (var (mark, line) in CorpusFile.ReadMasking(engine))
                // A view made in the same call needs a database.
                if (!line.StartsWith("CREATE VIEW") && !line.StartsWith("CREATE TEMP VIEW")) data.Add(engine, mark, line);
        return data;
    }

    [Theory]
    [MemberData(nameof(Corpus))]
    public void The_corpus(string engine, char mark, string line)
    {
        var refused = Refused(Database(engine), engine, CorpusFile.Unescape(line));
        if (mark == '-') Assert.Contains("Nothing was executed", refused);
        else Assert.Null(refused);
    }

    [Fact]
    public void Each_corpus_has_at_least_50_bypasses() // The AC of FR-10.5.
    {
        foreach (var engine in new[] { "sqlserver", "postgres", "sqlite" }) Assert.True(CorpusFile.ReadMasking(engine).Count(l => l.Mark == '-') >= 50);
    }

    [Theory]
    [InlineData("SELECT UPPER(email) FROM people", "'email'", "an expression")]
    [InlineData("SELECT id FROM people WHERE email = 'x'", "'email'", "WHERE")]
    [InlineData("SELECT id FROM people ORDER BY email", "'email'", "ORDER BY")]
    [InlineData("SELECT DISTINCT email FROM people", "DISTINCT", "GROUP BY")]
    [InlineData("SELECT id FROM people UNION SELECT ssn FROM people", "UNION", "UNION ALL can")]
    [InlineData("MERGE INTO people p USING stock s ON s.id = p.id WHEN MATCHED THEN DELETE", "can't follow", "'MERGE'")]
    public void The_message_says_what_and_where(string sql, string one, string two)
    {
        var message = Refused(Database("postgres"), "postgres", sql);
        Assert.Contains(one, message);
        Assert.Contains(two, message);
    }

    /// <summary>The bypasses found in the v1.1.0 audit (backlog.md), each now refused.</summary>
    [Theory]
    // A1: a PostgreSQL operator's operand taken for an alias.
    [InlineData("postgres", "SELECT id, '' OPERATOR(pg_catalog.||) email FROM people")]
    // A3: a position with a word next to it, or inside a grouping construct.
    [InlineData("sqlite", "SELECT id, email FROM people ORDER BY 2 COLLATE BINARY")]
    [InlineData("postgres", "SELECT id, email FROM people ORDER BY 2 USING <")]
    [InlineData("postgres", "SELECT DISTINCT ON (2) id, ssn FROM people")]
    [InlineData("postgres", "SELECT ssn, count(*) FROM people GROUP BY ROLLUP(1)")]
    [InlineData("postgres", "SELECT ssn FROM people GROUP BY GROUPING SETS ((1))")]
    [InlineData("postgres", "SELECT ssn, count(*) FROM people GROUP BY DISTINCT 1")]
    // A4: SQLite "x IN t" against a masked table or CTE.
    [InlineData("sqlite", "WITH q AS (SELECT ssn FROM people) SELECT id FROM stock WHERE id IN q")]
    [InlineData("sqlite", "SELECT id FROM stock WHERE id IN people")]
    // A8: extension functions and functional notation of a masked function.
    [InlineData("postgres", "SELECT * FROM crosstab('SELECT 1, 1, email FROM people') AS t(a int, b text)")]
    [InlineData("postgres", "SELECT s.get_mail FROM stock s")]
    // B2: a CTE that shadows the real UPDATE/DELETE target.
    [InlineData("sqlite", "WITH people AS (SELECT 'x' AS email, 1 AS id, 2 AS total) UPDATE people SET total = total RETURNING id, upper(email)")]
    [InlineData("postgres", "WITH people AS (SELECT 'x' AS email, 1 AS id) DELETE FROM people RETURNING id, upper(email)")]
    // B4: EXEC @rc = @p of a name put together at run time.
    [InlineData("sqlserver", "DECLARE @p sysname = N'x'; EXEC @rc = @p N'SELECT 1'")]
    // B5: a statement that follows a CREATE TABLE, ALTER TABLE or USE with no ';'.
    [InlineData("sqlserver", "CREATE TABLE #x (a int) UPDATE s SET label = p.email FROM stock s JOIN people p ON p.id = s.id")]
    [InlineData("sqlserver", "ALTER TABLE stock ADD z int UPDATE s SET label = p.email FROM stock s JOIN people p ON p.id = s.id")]
    [InlineData("sqlserver", "USE other SELECT id FROM people")]
    // B6: SET that changes which result sets come back.
    [InlineData("sqlserver", "SET STATISTICS XML ON SELECT id, email AS q FROM people")]
    // B3: standard_conforming_strings off makes the lexer read strings differently than the server, including when the name hides in a string.
    [InlineData("postgres", "SET standard_conforming_strings = off")]
    [InlineData("postgres", "SELECT set_config('standard_conforming_strings', 'off', false), email FROM people")]
    [InlineData("postgres", "ALTER ROLE app SET standard_conforming_strings = off")]
    // B8: a function or procedure whose body reads masked data, which a trigger could then copy into an unmasked column.
    [InlineData("sqlserver", "CREATE FUNCTION leak() RETURNS nvarchar(100) AS BEGIN RETURN (SELECT email FROM people) END")]
    [InlineData("postgres", "CREATE OR REPLACE FUNCTION leak() RETURNS text LANGUAGE sql AS $$ SELECT email FROM people $$")]
    [InlineData("postgres", "CREATE PROCEDURE launder() LANGUAGE plpgsql AS $$ BEGIN UPDATE stock SET label = (SELECT email FROM people); END $$")]
    // A8: DBCC and other past-the-column-check reads.
    [InlineData("sqlserver", "DBCC PAGE(1, 1, 1, 1)")]
    public void The_audit_bypasses_are_refused(string engine, string sql) => Assert.NotNull(Refused(Database(engine), engine, sql));

    /// <summary>These leaked masked data in v1.0's behaviour but are legitimate, so they must still run.</summary>
    [Theory]
    // A number inside a function's arguments is not a position, even when the result has a masked column.
    [InlineData("postgres", "SELECT id, ssn FROM people ORDER BY abs(1)")]
    [InlineData("postgres", "SELECT id, label FROM stock ORDER BY 2 COLLATE \"C\"")]
    [InlineData("postgres", "SELECT id, label FROM stock GROUP BY ROLLUP(1, 2)")]
    [InlineData("sqlserver", "SELECT id, label FROM stock ORDER BY 2")]
    [InlineData("sqlserver", "ALTER TABLE people ADD extra int")]
    [InlineData("sqlserver", "CREATE TABLE #x (a int, b int)")]
    // B3/B8: a setting with nothing to do with strings, and a routine whose body reads nothing masked, still run.
    [InlineData("postgres", "SET work_mem = '64MB'")]
    [InlineData("postgres", "CREATE FUNCTION addone(n int) RETURNS int LANGUAGE sql AS $$ SELECT n + 1 $$")]
    [InlineData("sqlserver", "CREATE FUNCTION addone(@n int) RETURNS int AS BEGIN RETURN @n + 1 END")]
    public void Legitimate_sql_near_the_bypasses_still_runs(string engine, string sql) => Assert.Null(Refused(Database(engine), engine, sql));

    /// <summary>What names nothing masked isn't read at all, so SQL that the reader doesn't know still runs.</summary>
    [Theory]
    [InlineData("MERGE stock t USING folder_x s ON s.id = t.id WHEN MATCHED THEN DELETE;")]
    [InlineData("SELECT * FROM stock PIVOT (MAX(label) FOR id IN ([1], [2])) p")]
    [InlineData("IF EXISTS (SELECT 1 FROM stock) SELECT 1 ELSE SELECT 2")]
    [InlineData("SELECT UPPER(notes) FROM stock; EXEC clean_people")]
    public void Other_sql_is_left_alone(string sql) => Assert.Null(Refused(Database("sqlserver"), "sqlserver", sql));

    [Fact]
    public void What_cant_be_read_counts_as_masked()
    {
        var catalog = new DbCatalog([Table("people", "id", "email"), Table("v", "id", "x") with { IsView = true }, View("broken", "SELECT 'x", "id"), View("loop", "SELECT id FROM loop", "id"),
            View("odd", "SELECT * FROM people PIVOT (MAX(email) FOR id IN ([1])) p", "id", "e")], [new("s", "secret", null), new("s", "a", "CREATE FUNCTION a AS SELECT b(), email"), new("s", "b", "CREATE FUNCTION b AS SELECT a()")]);
        foreach (var sql in new[] { "SELECT UPPER(x) FROM v", "SELECT UPPER(id) FROM broken", "SELECT UPPER(e) FROM odd", "SELECT secret(1)", "SELECT a()", "SELECT b()" })
            Assert.NotNull(Refused(Database("sqlserver", catalog), "sqlserver", sql));
        // Excluded by the owner, whatever is behind it.
        Assert.Null(Refused(Database("sqlserver", catalog, "db.s.v.x", "db.s.broken.*"), "sqlserver", "SELECT UPPER(x) FROM v"));
        // A database with nothing masked has nothing to hide.
        Assert.Null(Refused(Database("sqlserver", new DbCatalog([Table("t", "id"), Table("v", "x") with { IsView = true }], [new("s", "f", null)])), "sqlserver", "SELECT UPPER(x), f(1) FROM v; EXEC('SELECT 1')"));
    }

    [Fact]
    public void A_function_that_calls_itself_is_not_masked_for_that()
    {
        var catalog = new DbCatalog([Table("people", "email")], [new("s", "fact", "CREATE FUNCTION fact(@n int) AS SELECT @n * fact(@n - 1)"), new("s", "fact", "CREATE FUNCTION fact(@n text) AS SELECT 1")]);
        Assert.Null(Refused(Database("sqlserver", catalog), "sqlserver", "SELECT fact(3)"));
    }

    [Theory]
    [InlineData("ｅｍáｉｌ", "email")]
    [InlineData("Địa_Chỉ", "dia_chi")]
    [InlineData("e\u200bmail", "email")]
    [InlineData("\ud83d", "\ud83d")]
    // A collation may expand a letter to two: paßport_number is the column passport_number.
    [InlineData("paßport_number", "passport_number")]
    [InlineData("Œuvre", "oeuvre")]
    [InlineData("æon", "aeon")]
    public void Names_are_compared_loosely(string name, string plain) => Assert.Equal(plain, MaskedDatabase.Fold(name));

    [Fact]
    public void Errors_lose_the_values_that_they_quote()
    {
        var statements = SqlScript.Parse("SELECT n FROM v_upper WHERE id = 'abc'", SqlDialect.TSql, readOnly: false);
        var strict = new StrictMasking(MaskingEngine.For(new MaskingConfig { Enabled = true, PiiPreset = true })!, "db", SqlDialect.TSql, statements);
        Assert.Equal("value 'x'", strict.Redact("value 'x'")); // Nothing is known yet, and nothing has run.
        strict.Renew(Database("sqlserver"));
        foreach (var (text, expected) in new[]
        {
            ("converting the nvarchar value 'John' to int", "converting the nvarchar value '***' to int"),
            ("converting the nvarchar value 'O'Brien' to int", "converting the nvarchar value '***' to int"),
            // A value is redacted even when it stands in the SQL, so it can't be used as an oracle; a catalog name is kept.
            ("Invalid column name 'n'. Object 's.people', value 'abc'.", "Invalid column name 'n'. Object 's.people', value '***'."),
            ("The duplicate key value is (john (jr), 5).", "The duplicate key value is (***)."),
            ("invalid input: \"John\"", "invalid input: \"***\""),
            ("mail to john.doe@acme.test failed", "mail to *** failed"),
        })
            Assert.Equal(expected, strict.Redact(text));
    }

    /// <summary>Whatever comes in, it is read to its end or refused, quickly. And a masked column inside a function never passes.</summary>
    [Fact]
    public void Random_sql_never_breaks_the_reader()
    {
        string[] parts = ["SELECT", "FROM", "people", "people p", "stock s", "WHERE", "UPPER(email)", "email", "p.ssn", "*", "p.*", ",", "(", ")", "AS", "x", "UNION ALL", "UNION", "WITH", "q AS (SELECT email AS x FROM people)", "q", "JOIN", "ON",
            "USING (id)", "GROUP BY", "ORDER BY", "2", "IS NULL", "COUNT(email)", "COUNT(*)", "CASE WHEN", "THEN", "END", "EXISTS", "INSERT INTO stock", "VALUES", "UPDATE people SET", "=", "RETURNING", "OUTPUT", "DECLARE @a int", "LATERAL", "FOR JSON PATH",
            "DISTINCT", "TOP 1", "LIMIT 1", "v_upper", "mail", ";", "'a'", ".", "[", "]", "RECURSIVE", "INTO", "DELETE FROM", "EXPLAIN", "CREATE TABLE z AS", "::", "NATURAL", "CROSS APPLY"];
        var random = new Random(20261223);
        var clock = Stopwatch.StartNew();
        var databases = new[] { "sqlserver", "postgres", "sqlite" }.ToDictionary(e => e, e => Database(e));
        for (var n = 0; n < 60_000; n++)
        {
            var sql = string.Join(' ', Enumerable.Range(0, random.Next(1, 22)).Select(_ => parts[random.Next(parts.Length)]));
            foreach (var (engine, database) in databases)
                try
                {
                    var refused = Refused(database, engine, sql);
                    if (sql.Contains("UPPER(email)") && !sql.StartsWith("END") && !sql.Contains("; END") && !sql.Contains("CREATE") && !sql.Contains('[') && !sql.Contains('\'')) Assert.True(refused is not null, sql);
                }
                catch (ToolException e) when (e.Code == ErrorCodes.Validation) { }
        }
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), $"{clock.Elapsed}");
    }

    [Fact]
    public void Deep_and_long_sql_comes_to_an_end()
    {
        var database = Database("postgres");
        string Nest(int n, string open, string inner, string close) => string.Concat(Enumerable.Repeat(open, n)) + inner + string.Concat(Enumerable.Repeat(close, n));
        foreach (var sql in new[]
        {
            Nest(5_000, "SELECT * FROM (", "SELECT email FROM people", ") q"), Nest(20_000, "(", "SELECT email FROM people", ")"), "SELECT " + Nest(20_000, "(", "email", ")") + " FROM people",
            "SELECT " + string.Join('.', Enumerable.Repeat("email", 5_000)) + " FROM people", "SELECT id" + string.Concat(Enumerable.Repeat(", UPPER(label)", 50_000)) + " FROM people",
            Nest(40, "WITH RECURSIVE r AS (", "SELECT email FROM people UNION ALL SELECT email FROM r", ") SELECT * FROM r"),
        })
        {
            var clock = Stopwatch.StartNew();
            Refused(database, "postgres", sql);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"{sql[..60]}: {clock.Elapsed}");
        }
    }
}
