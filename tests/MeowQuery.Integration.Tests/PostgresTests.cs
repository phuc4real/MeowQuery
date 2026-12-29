using System.Diagnostics;
using System.Text.Json;
using MeowQuery.Connectors.PostgreSql;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Connectors;
using MeowQuery.Core.Sql;
using MeowQuery.Core.Tools;
using MeowQuery.Tests;
using Npgsql;
using Testcontainers.PostgreSql;

namespace MeowQuery.Integration.Tests;

public sealed class Postgres13Tests(PostgresFixture server, ITestOutputHelper output) : PostgresTests(server, output, 13);

public sealed class Postgres17Tests(PostgresFixture server, ITestOutputHelper output) : PostgresTests(server, output, 17);

/// <summary>SQL Server's tests on PostgreSQL, and what only PostgreSQL has.</summary>
public abstract class PostgresTests(PostgresFixture server, ITestOutputHelper output, int version) : IAsyncLifetime
{
    private const string Endless = "WITH RECURSIVE n(n) AS (SELECT 1::bigint UNION ALL SELECT n + 1 FROM n) SELECT n FROM n";
    private PostgresDatabase _db = null!;

    public async ValueTask InitializeAsync() => _db = await server.CreateAsync(version);

    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Each_statement_has_its_entry()
    {
        var answer = await _db.SqlAsync("SELECT id, name AS id FROM t ORDER BY t.id; UPDATE t SET v = 5 WHERE id < 3; DO $$ BEGIN RAISE NOTICE 'chào'; END $$; CREATE TABLE x (a int); SELECT 1 WHERE 1 = 0; INSERT INTO x VALUES (4) RETURNING a");
        Assert.Equal("""[[1,"một"],[2,"hai"],[3,null]]""", answer.Rows());
        Assert.Equal("""["id","id_1"]""", answer.Statement().GetProperty("columns").GetRawText());
        Assert.Equal(2, answer.Statement(1).GetProperty("count").GetInt32());
        Assert.Equal("""["chào"]""", answer.Data().GetProperty("messages").GetRawText());
        Assert.Equal((6, 0, "[[4]]"), (answer.Data().GetProperty("statements").GetArrayLength(), answer.Statement(4).GetProperty("count").GetInt32(), answer.Rows(5)));
    }

    [Fact]
    public async Task A_transaction_lives_through_a_call_and_no_longer()
    {
        var closed = await _db.SqlAsync("BEGIN; INSERT INTO t (v) VALUES (10); COMMIT");
        Assert.Equal("[]", closed.Data().GetProperty("messages").GetRawText());
        await _db.SqlAsync("BEGIN; INSERT INTO t (v) VALUES (11); ROLLBACK");
        var open = await _db.SqlAsync("START TRANSACTION; INSERT INTO t (v) VALUES (12)");
        Assert.Contains("rolled back", open.Data().GetProperty("messages")[0].GetString());
        Assert.Equal("[[10]]", (await _db.SqlAsync("SELECT v FROM t WHERE v >= 10")).Rows());
        // With the server's warnings off.
        var quiet = await _db.SqlAsync("SET client_min_messages = error; BEGIN; INSERT INTO t (v) VALUES (13); COMMIT");
        Assert.Equal("[]", quiet.Data().GetProperty("messages").GetRawText());
        quiet = await _db.SqlAsync("SET client_min_messages = error; BEGIN; INSERT INTO t (v) VALUES (14); COMMIT AND CHAIN; INSERT INTO t (v) VALUES (15)");
        Assert.Equal(1, quiet.Data().GetProperty("messages").GetArrayLength());
        Assert.Equal("[[10],[13],[14]]", (await _db.SqlAsync("SELECT v FROM t WHERE v >= 10 ORDER BY v")).Rows());
        // Once it is closed, a long result can be stopped again.
        Assert.Equal("max_rows", (await _db.SqlAsync("BEGIN; COMMIT; " + Endless, timeout: 10)).Statement(2).GetProperty("truncated_reason").GetString());
    }

    [Fact]
    public async Task Rows_stop_at_the_limit_and_the_query_is_cancelled()
    {
        foreach (var readOnly in new[] { false, true })
        {
            var watch = Stopwatch.StartNew();
            var answer = await _db.SqlAsync(Endless + "; SELECT 'next'", readOnly);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), watch.Elapsed.ToString());
            Assert.Equal((400, true, "max_rows"), (answer.Statement().GetProperty("count").GetInt32(), answer.Statement().GetProperty("truncated").GetBoolean(), answer.Statement().GetProperty("truncated_reason").GetString()));
            Assert.Equal("""[["next"]]""", answer.Rows(1));
        }
    }

    /// <summary>Each returns a million rows or more, so that the server is still sending when the limit is reached.</summary>
    [Fact]
    public async Task The_row_limit_does_not_undo_a_write()
    {
        Assert.Equal(10, (await _db.SqlAsync("INSERT INTO u SELECT n FROM generate_series(1, 300000) n RETURNING *", maxRows: 10)).Statement().GetProperty("count").GetInt32());
        Assert.Equal(300_001, await _db.ScalarAsync<long>("SELECT count(*) FROM u"));
        await _db.SqlAsync("TRUNCATE u; BEGIN; INSERT INTO u VALUES (7, 7); SELECT n FROM generate_series(1, 1000000) n; COMMIT", maxRows: 10);
        Assert.Equal(1, await _db.ScalarAsync<long>("SELECT count(*) FROM u"));
    }

    /// <summary>A SELECT can write through a function, and the SQL doesn't always show it.</summary>
    [Theory]
    [InlineData("""SELECT "writes"(n) FROM generate_series(1, 200000) n""")]
    [InlineData("""SELECT "Ghi_Đơn"(n) FROM generate_series(1, 200000) n""")]
    [InlineData("SELECT * FROM writing_view")]
    [InlineData("SELECT n ## 1 FROM generate_series(1, 200000) n")]
    [InlineData("SELECT CASE WHEN n > 199990 THEN writes(n) END FROM generate_series(1, 1000000) n WHERE n <= 199990 OR n > 800010")]
    public async Task The_row_limit_does_not_undo_a_SELECT_that_writes(string sql)
    {
        await _db.RunAsync("CREATE FUNCTION \"Ghi_Đơn\"(n int) RETURNS int LANGUAGE sql AS 'INSERT INTO u VALUES (n, n) RETURNING id'",
            "CREATE VIEW writing_view AS SELECT writes(n) FROM generate_series(1, 200000) n",
            "CREATE FUNCTION op(a int, b int) RETURNS int LANGUAGE sql AS 'INSERT INTO u VALUES (a, b) RETURNING id'", "CREATE OPERATOR ## (FUNCTION = op, LEFTARG = int, RIGHTARG = int)",
            "TRUNCATE u");
        Assert.Equal("max_rows", (await _db.SqlAsync(sql, maxRows: 10)).Statement().GetProperty("truncated_reason").GetString());
        Assert.Equal(sql.Contains("CASE") ? 199_990 : 200_000, await _db.ScalarAsync<long>("SELECT count(*) FROM u"));
    }

    /// <summary>Trying such a SELECT in a read-only transaction first would lose this row without a word.</summary>
    [Fact]
    public async Task A_function_that_hides_its_errors_still_writes()
    {
        await _db.RunAsync("CREATE FUNCTION careful() RETURNS text LANGUAGE plpgsql AS $$ BEGIN INSERT INTO u VALUES (60, 60); RETURN 'ok'; EXCEPTION WHEN OTHERS THEN RETURN SQLERRM; END $$");
        Assert.Equal("""[["ok"]]""", (await _db.SqlAsync("SELECT careful()")).Rows());
        Assert.Equal(1, await _db.ScalarAsync<long>("SELECT count(*) FROM u WHERE id = 60"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_slow_query_times_out(bool readOnly)
    {
        var watch = Stopwatch.StartNew();
        var answer = await _db.SqlAsync(readOnly ? "SELECT pg_sleep(60)" : "INSERT INTO t (v) VALUES (20); SELECT pg_sleep(60)", readOnly, timeout: 2);
        Assert.Equal("TIMEOUT", answer.Code());
        Assert.InRange(watch.Elapsed.TotalSeconds, 1.5, 12);
        Assert.Equal(!readOnly, answer.Error().Contains("1 statement(s) before it ran"));
        Assert.Equal("[[1]]", (await _db.SqlAsync("SELECT 1")).Rows());
        // A limit that the SQL sets itself is the database's own error.
        Assert.Contains("statement timeout", (await _db.SqlAsync("SET statement_timeout = 100; SELECT pg_sleep(60)")).Error());
        Assert.Equal("[[\"41s\"]]", (await _db.SqlAsync("SHOW statement_timeout")).Rows());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelling_a_call_ends_the_query_on_the_server(bool readOnly)
    {
        const string running = "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND state = 'active' AND query = 'SELECT pg_sleep(61)'";
        using var cts = new CancellationTokenSource();
        var call = _db.SqlAsync("SELECT pg_sleep(61)", readOnly, ct: cts.Token);
        await SqlServerExecuteTests.UntilAsync(async () => await _db.ScalarAsync<long>(running) == 1);
        var watch = Stopwatch.StartNew();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await SqlServerExecuteTests.UntilAsync(async () => await _db.ScalarAsync<long>(running) == 0);
        output.WriteLine($"gone after {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Errors_say_where()
    {
        var answer = await _db.SqlAsync("INSERT INTO t (v) VALUES (30); SELECT 1,\n  nme FROM t");
        Assert.Equal("EXECUTION_ERROR", answer.Code());
        Assert.Contains("\"nme\"", answer.Error());
        Assert.Contains("(error 42703, line 2)", answer.Error());
        Assert.Contains("Hint: ", answer.Error());
        Assert.Contains("(statement 2 of 2)", answer.Error());
        Assert.Contains("is kept", answer.Error());
        foreach (var copy in new[] { "COPY t FROM STDIN", "COPY t TO STDOUT" })
        {
            var refused = await _db.SqlAsync(copy);
            Assert.Equal("EXECUTION_ERROR", refused.Code());
            Assert.Contains("COPY to or from the client", refused.Error());
        }
        Assert.Equal("[[1]]", (await _db.SqlAsync("SELECT 1")).Rows());
    }

    [Fact]
    public async Task A_call_leaves_nothing_behind_in_the_pool()
    {
        Assert.Equal("EXECUTION_ERROR", (await _db.SqlAsync("BEGIN; UPDATE u SET v = 77; SELECT * FROM nope")).Code());
        await _db.SqlAsync("SELECT pg_advisory_lock(5); SET standard_conforming_strings = off; SET datestyle = 'German'");
        await _db.RunAsync("SET lock_timeout = '2s'", "UPDATE u SET v = 1");
        await SqlServerExecuteTests.UntilAsync(async () => await _db.ScalarAsync<long>("SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())") == 0);
        // A lock taken by a function of the user's own, on a tool that can write and one that can't.
        await _db.RunAsync("CREATE FUNCTION locks() RETURNS void LANGUAGE sql AS 'SELECT pg_advisory_lock(6)'");
        foreach (var readOnly in new[] { false, true })
        {
            Assert.Null((await _db.SqlAsync("SELECT locks()", readOnly)).Code());
            Assert.Equal(0, await _db.ScalarAsync<long>("SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())"));
        }
        Assert.Equal("""[["on","2026-12-22"]]""", (await _db.SqlAsync("SELECT current_setting('standard_conforming_strings'), DATE '2026-12-22'")).Rows());
    }

    [Fact]
    public async Task Values_keep_their_meaning()
    {
        await _db.RunAsync("CREATE TYPE pair AS (a int, b text)", "CREATE DOMAIN small AS int", "CREATE TYPE mood AS ENUM ('ok', 'so so')");
        Assert.Equal("""[["2026-12-22","08:05:01.5","08:05:01+07","2026-12-22T08:05:01.5","2026-12-22T01:05:01+00:00","0044-03-15 BC","infinity","1 mon 2 days 03:00:00"]]""", (await _db.SqlAsync("""
            SET timezone = 'UTC'; SELECT DATE '2026-12-22' a, TIME '08:05:01.5' b, TIMETZ '08:05:01+07' c, TIMESTAMP '2026-12-22 08:05:01.5' d, TIMESTAMPTZ '2026-12-22 08:05:01+07' e,
                DATE '0044-03-15 BC' f, TIMESTAMPTZ 'infinity' g, INTERVAL '1 month 2 days 3 hours' h
            """)).Rows(1));
        Assert.Equal("""[[1.50,"99999999999999999999999999999999999999","0.1234567890123456789012345678901","NaN",9007199254740991,"9007199254740993",0.1,1e+100,"-Infinity",true,"<binary:2 bytes>","0f8fad5b-d9cb-469f-a165-70867728950e"]]""", (await _db.SqlAsync("""
            SELECT 1.50 a, 99999999999999999999999999999999999999 b, 0.1234567890123456789012345678901 c, 'NaN'::numeric d, 9007199254740991 e, 9007199254740993 f, 0.1::float4 g, 1e100::float8 h,
                '-Infinity'::float8 i, true j, '\x0102'::bytea k, '0f8fad5b-d9cb-469f-a165-70867728950e'::uuid l
            """)).Rows().Replace("1E+100", "1e+100"));
        Assert.Equal("""[["(1,\"x y\")",5,"so so",[1,null,3],[["a,\"b\\","NULL"],[null,""]],[1,2],[],["so so"],["(1,2)"],[["2026-01-02T00:00:00"]],"{\"a\": 1}","[1,5)"]]""", (await _db.SqlAsync("""
            SELECT ROW(1, 'x y')::pair a, 5::small b, 'so so'::mood c, ARRAY[1, NULL, 3] d, ARRAY[['a,"b\', 'NULL'], [NULL, '']] e, '[0:1]={1,2}'::int[] f, '{}'::int[] g, ARRAY['so so'::mood] h,
                ARRAY['(1,2)'::point] i, ARRAY[[TIMESTAMP '2026-01-02']] j, '{"a":1}'::jsonb k, '[1,4]'::int4range l
            """)).Rows());
    }

    /// <summary>Npgsql lists the types once, when it first connects.</summary>
    [Fact]
    public async Task Types_made_later_read_the_same()
    {
        Assert.Equal("[[1]]", (await _db.SqlAsync("SELECT 1")).Rows());
        await _db.RunAsync("CREATE TYPE late AS ENUM ('a', 'b')", "CREATE DOMAIN late_int AS int", "CREATE TYPE odd",
            "CREATE FUNCTION odd_in(cstring) RETURNS odd LANGUAGE internal IMMUTABLE STRICT AS 'textin'", "CREATE FUNCTION odd_out(odd) RETURNS cstring LANGUAGE internal IMMUTABLE STRICT AS 'textout'",
            "CREATE TYPE odd (INPUT = odd_in, OUTPUT = odd_out, DELIMITER = ':', LIKE = text)");
        foreach (var readOnly in new[] { false, true })
            Assert.Equal("""[["a",["a","b"],[1,null],["x,y","z"],"(1,2),(0,0)",["(1,1),(0,0)","(3,3),(2,2)"]]]""", (await _db.SqlAsync("""
                SELECT 'a'::late a, '{a,b}'::late[] b, ARRAY[1, NULL]::late_int[] c, '{x,y:z}'::odd[] d, box '(1,2),(0,0)' e, ARRAY[box '(1,1),(0,0)', box '(3,3),(2,2)'] f
                """, readOnly)).Rows());
    }

    /// <summary>Two statements that the lexer took for one: the server itself must refuse them.</summary>
    [Fact]
    public async Task Npgsql_does_not_cut_the_SQL()
    {
        var config = _db.Config();
        var request = new ExecuteRequest([new SqlStatement("SELECT 1; SELECT 2", SqlScript.Parse("SELECT 1", SqlDialect.PostgreSql, false)[0].Tokens)], true, 400, 80_000, null);
        var answer = await TestDatabase.AnswerAsync(config, () => new PostgresConnector(config.Sources[0], config.Defaults).ExecuteAsync(request, default));
        Assert.Contains("multiple commands", answer.Error());
    }

    [Fact]
    public async Task The_corpus_never_writes()
    {
        var before = await _db.StateAsync();
        var cases = CorpusFile.Read("postgres").ToList();
        Assert.True(cases.Count(c => !c.Allowed) >= 200, "fewer than 200 cases");
        var ran = 0;
        foreach (var (allowed, line) in cases)
        {
            var answer = await _db.SqlAsync(CorpusFile.Unescape(line), readOnly: true, timeout: 10);
            var refused = answer.Code() is "READONLY_VIOLATION" or "VALIDATION_ERROR";
            Assert.True(refused != allowed, $"{line} -> {answer.GetRawText()}");
            if (!allowed) continue;
            if (answer.Code() is null) ran++;
            else output.WriteLine($"{line} -> {answer.Error()}");
        }
        Assert.Equal(before, await _db.StateAsync());
        output.WriteLine($"{ran} of {cases.Count(c => c.Allowed)} allowed cases ran without an error");
        Assert.True(ran >= cases.Count(c => c.Allowed) - 6, $"only {ran} allowed cases ran");
    }

    /// <summary>The corpus with the classifier left out. What layer 2 can't stop is known, and named here.</summary>
    [Theory]
    [InlineData("INSERT INTO u VALUES (50, 50)", "read-only transaction")]
    [InlineData("DROP TABLE u", "read-only transaction")]
    [InlineData("WITH x AS (DELETE FROM u RETURNING 1) SELECT * FROM x", "read-only transaction")]
    [InlineData("SELECT nextval('s')", "read-only transaction")]
    [InlineData("SELECT writes(50)", "read-only transaction")]
    [InlineData("CALL p()", "read-only transaction")]
    [InlineData("COMMIT; INSERT INTO u VALUES (50, 50)", "read-only transaction")]
    [InlineData("ROLLBACK; BEGIN; INSERT INTO u VALUES (50, 50); COMMIT", "read-only transaction")]
    [InlineData("SET TRANSACTION READ WRITE; INSERT INTO u VALUES (50, 50)", "read-only transaction")]
    [InlineData("SET SESSION CHARACTERISTICS AS TRANSACTION READ WRITE; INSERT INTO u VALUES (50, 50)", "read-only transaction")]
    [InlineData("SET default_transaction_read_only = off; INSERT INTO u VALUES (50, 50)", "read-only transaction")]
    [InlineData("SELECT set_config('transaction_read_only', 'off', false); INSERT INTO u VALUES (50, 50)", "read-write mode")]
    [InlineData("DO $$ BEGIN COMMIT; INSERT INTO u VALUES (50, 50); END $$", "invalid transaction termination")]
    [InlineData("DO $$ BEGIN SET TRANSACTION READ WRITE; INSERT INTO u VALUES (50, 50); END $$", "")]
    [InlineData("SELECT 1/0", "division by zero")]
    public async Task Layer_2_stops_writes(string sql, string error)
    {
        var before = await _db.StateAsync();
        var answer = await _db.Layer2Async(sql);
        Assert.Equal("EXECUTION_ERROR", answer.Code());
        Assert.Contains(error, answer.Error());
        Assert.Equal(before, await _db.StateAsync());
        Assert.Equal("[[1]]", (await _db.SqlAsync("SELECT 1", readOnly: true)).Rows());
    }

    [Fact]
    public async Task Concurrent_calls_do_not_disturb_each_other()
    {
        var config = _db.Config(readOnly: true);
        var answers = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => _db.CallAsync(config, ToolKind.ExecuteSql, new { sql = $"SELECT {i} AS n FROM t" })));
        for (var i = 0; i < answers.Length; i++) Assert.Equal($"[[{i}],[{i}],[{i}]]", answers[i].Rows());
    }

    // ---- search_objects

    private async Task<string> ObjectsAsync(object arguments, PostgresDatabase? db = null) =>
        (await (db ?? _db).CallAsync(_db.Config(), ToolKind.SearchObjects, arguments)).Data().GetProperty("objects").GetRawText();

    [Fact]
    public async Task Search_finds_each_type()
    {
        await _db.RunAsync("CREATE SCHEMA shop", "COMMENT ON SCHEMA shop IS 'Shop things'",
            """CREATE TABLE shop."Đơn" (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, code varchar(20) NOT NULL DEFAULT 'x', total numeric(18,4), tags text[], gone int)""",
            """ALTER TABLE shop."Đơn" DROP COLUMN gone""", """COMMENT ON TABLE shop."Đơn" IS 'Đơn hàng'""", """COMMENT ON COLUMN shop."Đơn".code IS 'The code'""",
            """CREATE UNIQUE INDEX ux_code ON shop."Đơn" (lower(code), total) INCLUDE (id)""", """INSERT INTO shop."Đơn" (total) VALUES (1), (2)""", """ANALYZE shop."Đơn" """,
            """CREATE VIEW shop.codes AS SELECT code FROM shop."Đơn" """, "CREATE FUNCTION shop.f() RETURNS int LANGUAGE sql AS 'SELECT 1'", "COMMENT ON FUNCTION shop.f IS 'One'",
            "CREATE TABLE shop.parts (d date) PARTITION BY RANGE (d)", "CREATE TABLE shop.parts_1 PARTITION OF shop.parts DEFAULT",
            "CREATE EXTENSION pg_stat_statements SCHEMA shop", "CREATE EXTENSION hstore SCHEMA shop");
        const string columns = """[{"name":"id","type":"bigint","nullable":false,"default":"GENERATED ALWAYS AS IDENTITY","description":null},{"name":"code","type":"character varying(20)","nullable":false,"default":"'x'::character varying","description":"The code"},{"name":"total","type":"numeric(18,4)","nullable":true,"default":null,"description":null},{"name":"tags","type":"text[]","nullable":true,"default":null,"description":null}]""";
        Assert.Equal("""[{"name":"public"},{"name":"shop"}]""", await ObjectsAsync(new { object_type = "schema" }));
        Assert.Equal("""[{"name":"shop","comment":"Shop things"}]""", await ObjectsAsync(new { object_type = "schema", pattern = "SH%", detail_level = "full" }));
        Assert.Equal("""[{"name":"t","schema":"public"},{"name":"u","schema":"public"},{"name":"parts","schema":"shop"},{"name":"parts_1","schema":"shop"},{"name":"Đơn","schema":"shop"}]""", await ObjectsAsync(new { object_type = "table" }));
        Assert.Equal("""[{"name":"Đơn","schema":"shop","column_count":4,"row_count":2,"comment":"Đơn hàng"}]""", await ObjectsAsync(new { object_type = "table", pattern = "đƠN", schema = "SHOP", detail_level = "summary" }));
        Assert.Equal("""[{"name":"Đơn","schema":"shop","column_count":4,"row_count":2,"comment":"Đơn hàng","columns":""" + columns + ""","indexes":[{"name":"ux_code","columns":["lower(code::text)","total"],"unique":true,"primary":false},{"name":"Đơn_pkey","columns":["id"],"unique":true,"primary":true}]}]""",
            await ObjectsAsync(new { object_type = "table", pattern = "Đ%", detail_level = "full" }));
        // Never analyzed.
        Assert.Equal("""[{"name":"t","schema":"public","column_count":9,"row_count":null,"comment":null}]""", await ObjectsAsync(new { object_type = "table", pattern = "t", detail_level = "summary" }));
        Assert.Equal("""[{"name":"v","schema":"public","column_count":1,"row_count":null,"comment":null},{"name":"codes","schema":"shop","column_count":1,"row_count":null,"comment":null}]""", await ObjectsAsync(new { object_type = "view", detail_level = "summary" }));
        Assert.Equal("""[{"name":"p","schema":"public"}]""", await ObjectsAsync(new { object_type = "procedure" }));
        Assert.Equal("""[{"name":"writes","schema":"public","comment":null},{"name":"f","schema":"shop","comment":"One"}]""", await ObjectsAsync(new { object_type = "function", detail_level = "full" }));
        Assert.Equal("""[{"name":"code","schema":"shop","table":"codes"},{"name":"code","schema":"shop","table":"Đơn"}]""", await ObjectsAsync(new { object_type = "column", pattern = "code" }));
        Assert.Equal(columns, (await ObjectsAsync(new { object_type = "column", schema = "shop", table = "đơn", detail_level = "full" })).Replace(",\"schema\":\"shop\",\"table\":\"Đơn\"", ""));
        Assert.Equal("""[{"name":"ux_code","schema":"shop","table":"Đơn","columns":["lower(code::text)","total"],"unique":true,"primary":false}]""", await ObjectsAsync(new { object_type = "index", pattern = "ux%", detail_level = "full" }));
    }

    [Fact]
    public async Task Search_reports_its_limits()
    {
        var one = (await _db.CallAsync(_db.Config(), ToolKind.SearchObjects, new { object_type = "table", limit = 1 })).Data();
        Assert.Equal((1, "limit"), (one.GetProperty("count").GetInt32(), one.GetProperty("truncated_reason").GetString()));
        var small = await _db.CallAsync(_db.Config(maxChars: 1000), ToolKind.SearchObjects, new { object_type = "table", detail_level = "full" });
        Assert.Equal("size", small.Data().GetProperty("truncated_reason").GetString());
    }

    [Fact]
    public async Task A_login_that_can_only_read_can_use_every_tool()
    {
        var login = "r_" + Guid.NewGuid().ToString("N");
        await _db.RunAsync($"CREATE ROLE {login} LOGIN PASSWORD 'reader-pw'", $"GRANT SELECT ON t TO {login}");
        var reader = _db.With(b => { b.Username = login; b.Password = "reader-pw"; });
        Assert.Contains("\"columns\":[{\"name\":\"id\"", await ObjectsAsync(new { object_type = "table", pattern = "t", detail_level = "full" }, reader));
        Assert.Equal("[[3]]", (await reader.SqlAsync("SELECT count(*) FROM t", readOnly: true)).Rows());
        Assert.Contains("permission denied", (await reader.SqlAsync("DELETE FROM t")).Error());
        // A plan of a write needs the right to write (spike S3).
        Assert.Equal(JsonValueKind.Array, (await reader.ExplainAsync("SELECT * FROM t", readOnly: true)).Data().GetProperty("plan").ValueKind);
        var write = await reader.ExplainAsync("UPDATE t SET v = 1", readOnly: true);
        Assert.Equal("EXECUTION_ERROR", write.Code());
        Assert.Contains("needs the right to make that write", write.Error());
    }

    [Fact]
    public async Task A_login_that_may_write_is_noticed()
    {
        var login = "w_" + Guid.NewGuid().ToString("N");
        await _db.RunAsync($"CREATE ROLE {login} LOGIN PASSWORD 'reader-pw'", $"GRANT SELECT ON t TO {login}");
        Assert.Null(await WritableAsync());
        await _db.RunAsync($"GRANT UPDATE (v) ON t TO {login}");
        Assert.Equal("at least one table", await WritableAsync());
        await _db.RunAsync($"REVOKE UPDATE (v) ON t FROM {login}", $"GRANT DELETE ON t TO {login}");
        Assert.Equal("at least one table", await WritableAsync());
        await _db.RunAsync($"ALTER ROLE {login} SUPERUSER");
        Assert.Equal("everything (it is a superuser)", await WritableAsync());

        Task<string?> WritableAsync()
        {
            var config = _db.With(b => { b.Username = login; b.Password = "reader-pw"; }).Config(readOnly: true);
            return new PostgresConnector(config.Sources[0], config.Defaults).WritableAsync(default);
        }
    }

    // ---- Connections

    [Fact]
    public async Task Each_sslmode_does_what_it_says()
    {
        var host = _db.With(b => b.Host = "localhost");
        var numeric = _db.With(b => b.Host = "127.0.0.1");
        var ca = "&sslrootcert=" + Uri.EscapeDataString(server.CaFile);
        var other = "&sslrootcert=" + Uri.EscapeDataString(server.OtherCaFile);
        Assert.Equal("off", await TlsAsync(host, "sslmode=disable"));
        Assert.Equal("on", await TlsAsync(host, "sslmode=require"));
        Assert.Equal("on", await TlsAsync(numeric, "sslmode=require"));
        Assert.Equal("SOURCE_UNAVAILABLE", await TlsAsync(host, "sslmode=require" + other));
        Assert.Equal("on", await TlsAsync(numeric, "sslmode=verify-ca" + ca));
        Assert.Equal("SOURCE_UNAVAILABLE", await TlsAsync(numeric, "sslmode=verify-ca" + other));
        Assert.Equal("SOURCE_UNAVAILABLE", await TlsAsync(numeric, "sslmode=verify-ca"));
        Assert.Equal("on", await TlsAsync(host, "sslmode=verify-full" + ca));
        Assert.Equal("SOURCE_UNAVAILABLE", await TlsAsync(numeric, "sslmode=verify-full" + ca));
        Assert.Equal("SOURCE_UNAVAILABLE", await TlsAsync(host, "sslmode=verify-full" + other));
        Assert.Equal("SOURCE_UNAVAILABLE", await TlsAsync(host, "sslmode=verify-full&sslrootcert=" + Uri.EscapeDataString(server.CaFile + ".missing")));

        async Task<string> TlsAsync(PostgresDatabase db, string query)
        {
            var answer = await db.CallAsync(db.Config(query: query), ToolKind.ExecuteSql, new { sql = "SELECT CASE WHEN ssl THEN 'on' ELSE 'off' END FROM pg_stat_ssl WHERE pid = pg_backend_pid()" });
            if (answer.Code() is { } code) output.WriteLine($"{query.Split('&')[0]}: {answer.Error()}");
            return answer.Code() ?? answer.Data().GetProperty("statements")[0].GetProperty("rows")[0][0].GetString()!;
        }
    }

    [Fact]
    public async Task The_search_path_applies()
    {
        await _db.RunAsync("CREATE SCHEMA app", "CREATE TABLE app.only_here (a int)");
        Assert.Equal("[]", (await _db.CallAsync(_db.Config(query: "search_path=app"), ToolKind.ExecuteSql, new { sql = "SELECT * FROM only_here" })).Rows());
    }

    [Fact]
    public async Task A_failed_connection_is_SOURCE_UNAVAILABLE()
    {
        var wrong = _db.With(b => b.Password = "Wr0ng-Password-Value");
        foreach (var db in new[] { wrong, _db.With(b => { b.Host = "127.0.0.1"; b.Port = 1; }), _db.With(b => b.Database = "no_such_db") })
        {
            var answer = await db.SqlAsync("SELECT 1");
            Assert.Equal("SOURCE_UNAVAILABLE", answer.Code());
            Assert.Contains("source 'pg' (postgres://", answer.Error());
            Assert.DoesNotContain(db.Settings.Password!, answer.GetRawText());
            output.WriteLine(answer.Error());
        }
    }

    /// <summary>The server ends the sessions, as a restart does: the pool's idle ones are dead, and the next call must not notice.</summary>
    [Fact]
    public async Task A_dead_connection_in_the_pool_is_replaced()
    {
        var calls = Enumerable.Range(0, 5).Select(_ => _db.SqlAsync("SELECT pg_sleep(0.2)", readOnly: true));
        Assert.All(await Task.WhenAll(calls), a => Assert.Null(a.Code()));
        await _db.RunAsync("SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()");
        for (var i = 0; i < 3; i++) Assert.Equal("[[1]]", (await _db.SqlAsync("SELECT 1")).Rows());
    }

    [Fact]
    public async Task A_connection_lost_during_a_call_is_SOURCE_UNAVAILABLE()
    {
        var answer = await _db.SqlAsync("INSERT INTO t (v) VALUES (40); SELECT pg_terminate_backend(pg_backend_pid())");
        Assert.Equal("SOURCE_UNAVAILABLE", answer.Code());
        Assert.Contains("1 statement(s) before it ran", answer.Error());
        Assert.Equal("[[1]]", (await _db.SqlAsync("SELECT 1")).Rows());
    }

    [Fact]
    public async Task A_source_that_comes_back_works_again()
    {
        await using var container = new PostgreSqlBuilder($"postgres:{version}").WithPortBinding(SqlServerConnectionTests.FreePort(), 5432).Build();
        await container.StartAsync();
        var db = new PostgresDatabase(new NpgsqlConnectionStringBuilder(container.GetConnectionString()));
        Assert.Equal("[[1]]", (await db.SqlAsync("SELECT 1")).Rows());
        await container.StopAsync();
        Assert.Equal("SOURCE_UNAVAILABLE", (await db.SqlAsync("SELECT 1")).Code());
        await container.StartAsync();
        Assert.Equal("[[1]]", (await db.SqlAsync("SELECT 1")).Rows());
    }
}

public sealed class PostgresSettingsTests
{
    private static NpgsqlConnectionStringBuilder Built(ConfigInput input)
    {
        var result = ConfigLoader.Load(input);
        Assert.Empty(result.Errors);
        return new NpgsqlConnectionStringBuilder(PostgresConnector.ConnectionString(result.Config!.Sources[0], result.Config.Defaults));
    }

    [Fact]
    public void Settings_reach_the_driver()
    {
        var b = Built(new ConfigInput(new Dictionary<string, string> { ["P"] = "a;b='c" }, Dsn: "postgresql://u:${P}@h:5433/db?search_path=app"));
        Assert.Equal(("h", 5433, "db", "u", "a;b='c", "app"), (b.Host, b.Port, b.Database, b.Username, b.Password, b.SearchPath));
        // A remote host must encrypt, so no one in the middle can turn TLS off (spike D1); localhost has no network to protect.
        Assert.Equal((SslMode.Require, GssEncryptionMode.Disable, 15, 10, "MeowQuery"), (b.SslMode, b.GssEncryptionMode, b.Timeout, b.MaxPoolSize, b.ApplicationName));
        Assert.Equal(SslMode.Prefer, Built(new ConfigInput(new Dictionary<string, string>(), Dsn: "postgresql://u@localhost/db")).SslMode);
        var source = new SourceConfig { Id = "x", Engine = DbEngine.PostgreSql, ConnectionString = "Host=h;Timeout=15;Maximum Pool Size=3;Application Name=mine;Multiplexing=true", MaxPoolSize = 10 };
        var raw = new NpgsqlConnectionStringBuilder(PostgresConnector.ConnectionString(source, new DefaultsConfig(1, 1, 5)));
        Assert.Equal((15, 3, "mine", false), (raw.Timeout, raw.MaxPoolSize, raw.ApplicationName, raw.Multiplexing));
        Assert.False(PostgresConnector.Accepts(new SourceConfig { Id = "x", Engine = DbEngine.PostgreSql, ConnectionString = "Host=h;Bogus=1", MaxPoolSize = 10 }, new DefaultsConfig(1, 1, 5)));
    }
}
