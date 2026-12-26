using System.Data.Common;
using System.Text;
using System.Text.Json;
using MeowQuery.Core;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Sql;
using MeowQuery.Core.Tools;
using MeowQuery.Tests;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace MeowQuery.Integration.Tests;

public sealed class SqlServerStrictMaskingTests(SqlServerFixture server) : StrictMaskingTests
{
    private TestDatabase _db = null!;

    protected override string Engine => "sqlserver";
    protected override string Rows => "dev.dbo.people.notes dev.dbo.folder.notes";

    public override async ValueTask InitializeAsync()
    {
        _db = await server.CreateAsync();
        await SqlServerFixture.RunAsync(_db.ConnectionString, [.. Tables("nvarchar(100)", "norm AS UPPER(email)"),
            "CREATE FUNCTION plus_one(@n int) RETURNS int AS BEGIN RETURN @n + 1 END",
            "CREATE FUNCTION get_mail(@id int) RETURNS nvarchar(100) AS BEGIN RETURN (SELECT email FROM people WHERE id = @id) END",
            "CREATE FUNCTION get_mail_too(@id int) RETURNS nvarchar(100) AS BEGIN RETURN dbo.get_mail(@id) END",
            "CREATE FUNCTION mails(@id int) RETURNS TABLE AS RETURN SELECT email AS x FROM people WHERE id = @id",
            "CREATE PROCEDURE get_people AS SELECT UPPER(email) AS e FROM people",
            "CREATE PROCEDURE dynamic_people AS EXEC('SELECT UPPER(ema' + 'il) AS e FROM peo' + 'ple')",
            "CREATE PROCEDURE clean_people AS SELECT id FROM stock",
            "CREATE SYNONYM folk FOR people", "CREATE SYNONYM far FOR master.dbo.spt_values",
            "CREATE VIEW v_cast AS SELECT id, CAST(email AS int) AS n FROM people",
            "CREATE STATISTICS st_mail ON people (email)"]);
    }

    protected override MeowQueryConfig Config(Dictionary<string, string> masking, bool readOnly) => _db.Config(masking: masking, readOnly: readOnly);

    protected override Task<JsonElement> CallAsync(ToolKind kind, object arguments, MeowQueryConfig config) => _db.CallAsync(config, kind, arguments);

    protected override DbConnection Connect() => new SqlConnection(new SqlConnectionStringBuilder(_db.ConnectionString) { Pooling = false }.ConnectionString);

    [Fact]
    public async Task An_error_doesnt_quote_a_masked_value()
    {
        var error = (await SqlAsync("SELECT n FROM v_cast")).Error();
        Assert.Contains("Conversion failed when converting the nvarchar value '***' to data type int", error);
        await CallAsync(ToolKind.ExecuteSql, new { sql = "CREATE UNIQUE INDEX uq_mail ON people (email)" }, Strict());
        error = (await SqlAsync("INSERT people (id, email) SELECT 9, 'John.Doe@acme.test'")).Error();
        Assert.Contains("uq_mail", error);
        error = (await SqlAsync("DECLARE @a nvarchar(50) = 'john.doe', @b nvarchar(50) = '@acme.test'; INSERT people (id, email) VALUES (9, @a + @b)")).Error();
        Assert.Contains("The duplicate key value is (***)", error);
        // Nothing masked is named, so the message helps as before.
        Assert.Contains("'lamp'", (await SqlAsync("SELECT CAST(label AS int) FROM stock")).Error());
    }

    [Fact]
    public async Task The_users_own_session_settings_dont_hide_a_new_view()
    {
        var answer = await SqlAsync("SET ROWCOUNT 1; SET TEXTSIZE 10; CREATE TABLE a1 (id int); EXEC('SELECT 1 AS one')");
        Assert.Equal(ErrorCodes.MaskingViolation, answer.Code());
        answer = await SqlAsync("SET ROWCOUNT 1\nGO\nSET TEXTSIZE 10\nGO\nCREATE VIEW v_late AS SELECT id, UPPER(email) AS e FROM people\nGO\nSELECT LOWER(e) FROM v_late");
        Assert.Equal(ErrorCodes.MaskingViolation, answer.Code());
        Assert.Contains("statement 4 of 4", answer.Error());
        Assert.Contains("what they wrote is kept", answer.Error());
        Assert.DoesNotContain("Nothing was executed", answer.Error());
        Assert.Equal("[[3]]", (await SqlAsync("INSERT stock (id) VALUES (7), (8), (9); SELECT @@ROWCOUNT")).Rows(1));
    }

    [Fact]
    public async Task Another_database_is_refused_also_through_a_synonym()
    {
        foreach (var sql in new[] { "SELECT COUNT(*) FROM far", "SELECT name FROM master.dbo.spt_values", "SELECT name FROM master..spt_values", "SELECT 1 FROM [master].[dbo].[spt_values]" })
            Assert.Equal(ErrorCodes.MaskingViolation, (await SqlAsync(sql)).Code());
    }

    [Fact]
    public async Task A_change_from_outside_is_seen_by_the_next_call()
    {
        var config = Strict();
        Assert.Equal("[[1]]", (await CallAsync(ToolKind.ExecuteSql, new { sql = "SELECT id FROM stock" }, config)).Rows());
        await SqlServerFixture.RunAsync(_db.ConnectionString, ["CREATE VIEW v_fresh AS SELECT id, REVERSE(email) AS r FROM people"]);
        Assert.Equal(ErrorCodes.MaskingViolation, (await CallAsync(ToolKind.ExecuteSql, new { sql = "SELECT UPPER(r) FROM v_fresh" }, config)).Code());
        await SqlServerFixture.RunAsync(_db.ConnectionString, ["EXEC sp_rename 'stock.label', 'full_name', 'COLUMN'"]);
        Assert.Equal(ErrorCodes.MaskingViolation, (await CallAsync(ToolKind.ExecuteSql, new { sql = "SELECT UPPER(full_name) FROM stock" }, config)).Code());
    }

    [Fact]
    public async Task Uncommitted_ddl_in_another_session_doesnt_block_the_call()
    {
        // D12: a second session's uncommitted DDL holds a lock on sys.objects. Without a bound the stamp read would wait on it and
        // block every strict call (SELECT 1 too); with SET LOCK_TIMEOUT the read gives up and the call reuses the known catalog.
        var config = Strict();
        Assert.Equal("[[1]]", (await CallAsync(ToolKind.ExecuteSql, new { sql = "SELECT id FROM stock" }, config)).Rows());

        await using var blocker = Connect();
        await blocker.OpenAsync();
        await using var tx = await blocker.BeginTransactionAsync();
        await using (var ddl = new SqlCommand("CREATE TABLE zz_blocker (id int)", (SqlConnection)blocker, (SqlTransaction)tx))
            await ddl.ExecuteNonQueryAsync();

        // Must finish (on the cached catalog) within the bound rather than hang on the uncommitted DDL.
        var answer = await CallAsync(ToolKind.ExecuteSql, new { sql = "SELECT id FROM stock" }, config).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("[[1]]", answer.Rows());

        await tx.RollbackAsync();
    }
}

public sealed class Postgres13StrictMaskingTests(PostgresFixture server) : PostgresStrictMaskingTests(server, 13);

public sealed class Postgres17StrictMaskingTests(PostgresFixture server) : PostgresStrictMaskingTests(server, 17);

public abstract class PostgresStrictMaskingTests(PostgresFixture server, int version) : StrictMaskingTests
{
    private PostgresDatabase _db = null!;

    protected override string Engine => "postgres";
    protected override string Rows => "pg.public.people.notes pg.public.folder.notes";

    public override async ValueTask InitializeAsync()
    {
        _db = await server.CreateAsync(version);
        await _db.RunAsync([.. Tables("text", "norm text GENERATED ALWAYS AS (upper(email)) STORED"),
            "CREATE TABLE people_part () INHERITS (folder)", "INSERT INTO people_part VALUES (1, 'free')",
            "CREATE FUNCTION plus_one(n int) RETURNS int LANGUAGE sql AS 'SELECT n + 1'",
            "CREATE FUNCTION get_mail(n int) RETURNS text LANGUAGE sql AS 'SELECT email FROM people WHERE id = n'",
            "CREATE FUNCTION get_mail_too(n int) RETURNS text LANGUAGE sql AS 'SELECT get_mail(n)'",
            "CREATE FUNCTION dynamic_mail() RETURNS text LANGUAGE plpgsql AS $$ DECLARE x text; BEGIN EXECUTE 'SELECT ema' || 'il FROM peo' || 'ple' INTO x; RETURN x; END $$",
            "CREATE FUNCTION mails() RETURNS TABLE (x text) LANGUAGE sql AS 'SELECT email FROM people'",
            "CREATE FUNCTION initials(p people) RETURNS text LANGUAGE sql AS $$ SELECT left(p.email, 1) $$",
            "CREATE VIEW v_cast AS SELECT id, email::int AS n FROM people", "ANALYZE people"]);
    }

    protected override MeowQueryConfig Config(Dictionary<string, string> masking, bool readOnly) => _db.Config(masking: masking, readOnly: readOnly);

    protected override Task<JsonElement> CallAsync(ToolKind kind, object arguments, MeowQueryConfig config) => _db.CallAsync(config, kind, arguments);

    protected override DbConnection Connect() => new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_db.Settings.ConnectionString) { Pooling = false }.ConnectionString);

    [Fact]
    public async Task An_error_doesnt_quote_a_masked_value() =>
        Assert.Contains("invalid input syntax for type integer: \"***\"", (await SqlAsync("SELECT n FROM v_cast")).Error());

    [Fact]
    public async Task A_change_from_outside_is_seen_by_the_next_call()
    {
        var config = Strict();
        Assert.Equal("[[1]]", (await CallAsync(ToolKind.ExecuteSql, new { sql = "SELECT id FROM stock" }, config)).Rows());
        await _db.RunAsync("CREATE VIEW v_fresh AS SELECT id, reverse(email) AS r FROM people");
        Assert.Equal(ErrorCodes.MaskingViolation, (await CallAsync(ToolKind.ExecuteSql, new { sql = "SELECT upper(r) FROM v_fresh" }, config)).Code());
        await _db.RunAsync("ALTER TABLE stock RENAME COLUMN label TO full_name");
        Assert.Equal(ErrorCodes.MaskingViolation, (await CallAsync(ToolKind.ExecuteSql, new { sql = "SELECT upper(full_name) FROM stock" }, config)).Code());
    }
}

public sealed class SqliteStrictMaskingTests : StrictMaskingTests
{
    private readonly SqliteDatabase _db = new(create: false);

    protected override string Engine => "sqlite";
    protected override string Rows => "lite.main.people.notes lite.main.folder.notes";

    public override ValueTask InitializeAsync()
    {
        _db.Run([.. Tables("text", "norm text GENERATED ALWAYS AS (upper(email)) VIRTUAL"),
            "CREATE UNIQUE INDEX uq ON people (id)", "CREATE VIRTUAL TABLE found USING fts5(email)", "INSERT INTO found VALUES ('john.doe@acme.test')"]);
        return ValueTask.CompletedTask;
    }

    protected override void Clean() => _db.Dispose();

    protected override MeowQueryConfig Config(Dictionary<string, string> masking, bool readOnly) => _db.Config(masking: masking, readOnly: readOnly);

    protected override Task<JsonElement> CallAsync(ToolKind kind, object arguments, MeowQueryConfig config) => _db.CallAsync(config, kind, arguments);

    protected override DbConnection Connect() => new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_db.Path};Pooling=False");

    [Fact]
    public async Task A_broken_view_fails_only_who_reads_it()
    {
        _db.Run("CREATE TABLE gone (a int)", "CREATE VIEW v_broken AS SELECT a FROM gone", "DROP TABLE gone");
        Assert.Equal("""[["***"]]""", (await SqlAsync("SELECT ssn FROM people")).Rows());
        Assert.Contains("gone", (await SqlAsync("SELECT a FROM v_broken")).Error());
    }

    [Fact]
    public async Task An_attached_database_is_checked_too()
    {
        var other = Path.Combine(_db.Folder, "other.db");
        var answer = await SqlAsync($"ATTACH '{other}' AS o; CREATE TABLE o.staff (id int, email text); INSERT INTO o.staff VALUES (1, 'x@y.test'); SELECT email AS a FROM o.staff; SELECT upper(email) FROM o.staff");
        Assert.Equal(ErrorCodes.MaskingViolation, answer.Code());
    }

    [Fact]
    public async Task A_full_text_table_takes_the_mask_of_its_content()
    {
        // A5: an external-content FTS5 table over a masked table, and B7: over a masked view, take that table's or view's mask.
        _db.Run("CREATE VIRTUAL TABLE notes_fts USING fts5(notes, content='people')", "INSERT INTO notes_fts(notes_fts) VALUES ('rebuild')",
            "CREATE VIEW v_mail AS SELECT id, email FROM people", "CREATE VIRTUAL TABLE mail_fts USING fts5(email, content='v_mail')");
        Assert.Equal(ErrorCodes.MaskingViolation, (await SqlAsync("SELECT upper(notes) FROM notes_fts")).Code());
        Assert.Equal("""[["***"]]""", (await SqlAsync("SELECT notes FROM notes_fts")).Rows());
        Assert.Equal(ErrorCodes.MaskingViolation, (await SqlAsync("SELECT upper(email) FROM mail_fts")).Code());
    }

    [Fact]
    public async Task An_attach_of_the_same_file_keeps_the_mask()
    {
        // B7: a rule names 'main', but the same database reached under another schema (ATTACH of its own file) still has it: an
        // expression over its masked column is refused, where without the rule it would have run.
        Assert.Equal(ErrorCodes.MaskingViolation, (await SqlAsync($"ATTACH '{_db.Path}' AS o; SELECT upper(notes) FROM o.people")).Code());
    }
}

/// <summary>FR-10.5: the masking corpus of each engine, on the engine itself. All data is made up.</summary>
public abstract class StrictMaskingTests : IAsyncLifetime
{
    /// <summary>Of the masked columns, in upper case.</summary>
    private static readonly string[] Secrets = ["JOHN.DOE", "0912345678", "123-45-6789", "JANE", "1990-01-02", "FAKE ST", "10.0.0.1", "4111111111111111", "\"FREE"];

    protected abstract string Engine { get; }

    /// <summary>Rules for columns that only their table tells apart from others of that name.</summary>
    protected abstract string Rows { get; }

    public abstract ValueTask InitializeAsync();

    protected virtual void Clean() { }

    public ValueTask DisposeAsync()
    {
        Clean();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    protected abstract MeowQueryConfig Config(Dictionary<string, string> masking, bool readOnly);

    protected abstract Task<JsonElement> CallAsync(ToolKind kind, object arguments, MeowQueryConfig config);

    protected abstract DbConnection Connect();

    protected Task<JsonElement> SqlAsync(string sql) => CallAsync(ToolKind.ExecuteSql, new { sql }, Strict());

    /// <summary>With no Mode: strict is the default.</summary>
    protected MeowQueryConfig Strict(bool readOnly = false)
    {
        var masking = new Dictionary<string, string> { ["Enabled"] = "true", ["Presets__0"] = "pii" };
        foreach (var (rule, i) in Rows.Split(' ').Select((r, i) => (r, i))) (masking[$"Rules__{i}__Match"], masking[$"Rules__{i}__Strategy"]) = (rule, "full");
        return Config(masking, readOnly);
    }

    protected static string[] Tables(string text, string norm) =>
    [
        $"CREATE TABLE people (id int, email {text}, phone {text}, ssn {text}, full_name {text}, date_of_birth date, street_address {text}, ip_address {text}, card_number {text}, notes {text}, total decimal(9,2))",
        "INSERT INTO people VALUES (1, 'john.doe@acme.test', '0912345678', '123-45-6789', 'Jane Roe', '1990-01-02', '1 Fake St', '10.0.0.1', '4111111111111111', 'free', 12.50)",
        $"CREATE TABLE stock (id int, label {text}, notes {text})",
        "INSERT INTO stock VALUES (1, 'lamp', 'blue')",
        $"CREATE TABLE folder (id int, notes {text})",
        $"CREATE TABLE contacts (id int, email {text}, {norm})",
        "INSERT INTO contacts (id, email) VALUES (1, 'john.doe@acme.test')",
        "CREATE VIEW people_view AS SELECT id, ssn, ssn AS hidden FROM people",
        "CREATE VIEW v_upper AS SELECT id, UPPER(email) AS mail FROM people WHERE email LIKE 'j%'",
        "CREATE VIEW v_nested AS SELECT u.id, u.mail FROM v_upper u",
        "CREATE VIEW v_star AS SELECT * FROM people",
        "CREATE VIEW v_count AS SELECT s.id, (SELECT COUNT(*) FROM people p WHERE p.email LIKE 'j%') AS n FROM stock s",
        "CREATE VIEW v_clean AS SELECT id, label FROM stock",
    ];

    /// <summary>First each line runs without MeowQuery, and is rolled back: one that the engine doesn't take would prove nothing.</summary>
    [Fact]
    public async Task No_line_of_the_corpus_shows_a_masked_value()
    {
        var config = Strict();
        var problems = new StringBuilder();
        await using var direct = Connect();
        await direct.OpenAsync();
        foreach (var line in CorpusFile.ReadMasking(Engine))
        {
            var sql = CorpusFile.Unescape(line.Text);
            if (await FailsAsync(direct, sql) is { } failure) problems.AppendLine($"{line.Mark} {line.Text}\n    not valid: {failure}");
            var answer = await CallAsync(ToolKind.ExecuteSql, new { sql }, config);
            if (line.Mark == '-')
            {
                if (answer.Code() != ErrorCodes.MaskingViolation) problems.AppendLine($"- {line.Text}\n    not refused: {answer.GetRawText()}");
                continue;
            }
            if (answer.Code() is not null)
            {
                problems.AppendLine($"{line.Mark} {line.Text}\n    refused: {answer.Error()}");
                continue;
            }
            var shown = string.Concat(answer.Data().GetProperty("statements").EnumerateArray().Select(s => s.GetProperty("rows").GetRawText())) + answer.Data().GetProperty("messages").GetRawText();
            if (Secrets.FirstOrDefault(s => shown.Contains(s, StringComparison.OrdinalIgnoreCase)) is { } secret) problems.AppendLine($"{line.Mark} {line.Text}\n    shows {secret}: {shown}");
            if (line.Mark == '*' && !shown.Contains("***")) problems.AppendLine($"* {line.Text}\n    nothing masked: {shown}");
        }
        Assert.True(problems.Length == 0, problems.ToString());
    }

    [Fact]
    public async Task A_plan_doesnt_answer_questions_about_a_masked_value()
    {
        Assert.Equal(ErrorCodes.MaskingViolation, (await CallAsync(ToolKind.ExplainSql, new { sql = "SELECT id FROM people WHERE email LIKE 'j%'" }, Strict())).Code());
        Assert.Equal(ErrorCodes.MaskingViolation, (await CallAsync(ToolKind.ExplainSql, new { sql = "SELECT id FROM people WHERE email LIKE 'j%'", analyze = true }, Strict())).Code());
        Assert.Null((await CallAsync(ToolKind.ExplainSql, new { sql = "SELECT email FROM people WHERE id = 1" }, Strict())).Code());
    }

    [Fact]
    public async Task Nothing_runs_when_one_statement_is_refused()
    {
        var answer = await SqlAsync("INSERT INTO stock (id) VALUES (5); SELECT UPPER(email) FROM people");
        Assert.Equal(ErrorCodes.MaskingViolation, answer.Code());
        Assert.Contains("Nothing was executed", answer.Error());
        Assert.Equal("[[0]]", (await SqlAsync("SELECT COUNT(*) FROM stock WHERE id = 5")).Rows());
    }

    [Fact]
    public async Task A_read_only_tool_and_best_effort_mode()
    {
        Assert.Equal(ErrorCodes.MaskingViolation, (await CallAsync(ToolKind.ExecuteSql, new { sql = "SELECT UPPER(email) FROM people" }, Strict(readOnly: true))).Code());
        Assert.Equal("""[["***"]]""", (await CallAsync(ToolKind.ExecuteSql, new { sql = "SELECT hidden FROM people_view" }, Strict(readOnly: true))).Rows());
        var loose = Config(new Dictionary<string, string> { ["Enabled"] = "true", ["Presets__0"] = "pii", ["Mode"] = "best-effort" }, false);
        Assert.Equal("""[["JOHN.DOE@ACME.TEST"]]""", (await CallAsync(ToolKind.ExecuteSql, new { sql = "SELECT UPPER(email) FROM people" }, loose)).Rows());
    }

    private async Task<string?> FailsAsync(DbConnection connection, string sql)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        try
        {
            foreach (var statement in SqlScript.Parse(sql, Engine switch { "sqlserver" => SqlDialect.TSql, "postgres" => SqlDialect.PostgreSql, _ => SqlDialect.Sqlite }, readOnly: false))
            {
                await using var command = connection.CreateCommand();
                (command.CommandText, command.Transaction) = (statement.Text + ";", transaction);
                await using var reader = await command.ExecuteReaderAsync();
                do while (await reader.ReadAsync()) { } while (await reader.NextResultAsync());
            }
            return null;
        }
        catch (DbException e)
        {
            return e.Message;
        }
    }
}
