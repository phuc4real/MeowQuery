using System.Text.Json;
using Npgsql;

internal static class PostgresProbe
{
    public static async Task Run(string cs)
    {
        // As MeowQuery runs it (M1.4).
        AppContext.SetSwitch("Npgsql.EnableSqlRewriting", false);
        var builder = new NpgsqlConnectionStringBuilder(cs) { Pooling = false };
        await using (var admin = new NpgsqlConnection(builder.ConnectionString))
        {
            await admin.OpenAsync();
            await Exec(admin, "DROP DATABASE IF EXISTS s3 WITH (FORCE)");
            await Exec(admin, "CREATE DATABASE s3");
        }
        builder.Database = "s3";
        var db = builder.ConnectionString;
        await using (var c = new NpgsqlConnection(db))
        {
            await c.OpenAsync();
            await Exec(c, "CREATE TABLE t (id serial PRIMARY KEY, v int, w int)");
            await Exec(c, "INSERT INTO t (v, w) SELECT g, 1 FROM generate_series(1, 10000) g");
            await Exec(c, "ANALYZE t");
            await Exec(c, "CREATE SEQUENCE s");
            await Exec(c, "SELECT nextval('s')");
            await Exec(c, "CREATE TABLE side (n int)");
            await Exec(c, "CREATE FUNCTION f_ins() RETURNS int LANGUAGE sql VOLATILE AS $$ INSERT INTO side VALUES (1) RETURNING 1 $$");
            await Exec(c, "CREATE TABLE t2 (v int)");
            await Exec(c, "CREATE FUNCTION trg() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN INSERT INTO side VALUES (2); RETURN NEW; END $$");
            await Exec(c, "CREATE TRIGGER t2_ins AFTER INSERT ON t2 FOR EACH ROW EXECUTE FUNCTION trg()");
            await Exec(c, "DROP ROLE IF EXISTS s3_ro");
            await Exec(c, "CREATE ROLE s3_ro LOGIN PASSWORD 's3-spike-pass'");
            await Exec(c, "GRANT SELECT ON ALL TABLES IN SCHEMA public TO s3_ro");
            Console.WriteLine($"server {c.PostgreSqlVersion}");
        }

        Console.WriteLine("== A. Estimated: BEGIN TRANSACTION READ ONLY; EXPLAIN (FORMAT JSON) <sql>; ROLLBACK");
        (string Name, string Sql, string? Check)[] cases =
        [
            ("SELECT", "SELECT * FROM t WHERE v > 10", null),
            ("INSERT", "INSERT INTO t (v) VALUES (42)", "SELECT count(*) FROM t WHERE v = 42"),
            ("UPDATE", "UPDATE t SET w = 2 WHERE v < 100", "SELECT count(*) FROM t WHERE w = 2"),
            ("DELETE", "DELETE FROM t WHERE v < 100", "SELECT count(*) FROM t"),
            ("MERGE (15+)", "MERGE INTO t USING (SELECT 1 AS v) s ON t.v = s.v WHEN MATCHED THEN UPDATE SET w = 3", "SELECT count(*) FROM t WHERE w = 3"),
            ("serial INSERT", "INSERT INTO t (v) VALUES (43)", "SELECT last_value FROM t_id_seq"),
            ("nextval", "SELECT nextval('s')", "SELECT last_value FROM s"),
            ("volatile function", "SELECT f_ins()", "SELECT count(*) FROM side"),
            ("data-modifying CTE", "WITH x AS (INSERT INTO t (v) VALUES (44) RETURNING id) SELECT * FROM x", "SELECT count(*) FROM t WHERE v = 44"),
            ("trigger", "INSERT INTO t2 VALUES (1)", "SELECT count(*) FROM side"),
            ("CREATE TABLE AS", "CREATE TABLE t_copy AS SELECT * FROM t", "SELECT count(*) FROM pg_tables WHERE tablename = 't_copy'"),
            ("SELECT INTO", "SELECT * INTO t_copy2 FROM t", "SELECT count(*) FROM pg_tables WHERE tablename = 't_copy2'"),
            ("CREATE TABLE", "CREATE TABLE newt (a int)", null),
            ("$1 parameter", "SELECT * FROM t WHERE id = $1", null),
            ("CALL", "CALL nothing()", null),
            ("already EXPLAIN", "EXPLAIN SELECT 1", null),
            ("two statements", "SELECT 1; SELECT 2", null),
            ("syntax error", "SELEC 1", null),
        ];
        foreach (var (name, sql, check) in cases)
        {
            var before = check is null ? null : await Scalar(db, check);
            var outcome = await Explain(db, "BEGIN TRANSACTION READ ONLY", $"EXPLAIN (FORMAT JSON) {sql}");
            var after = check is null ? "" : $" | check: {before} -> {await Scalar(db, check)}";
            Console.WriteLine($"{name,-22} {outcome}{after}");
        }

        Console.WriteLine();
        Console.WriteLine("== B. Actual: BEGIN; EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) <sql>; ROLLBACK");
        (string Name, string Sql, string? Check)[] actual =
        [
            ("SELECT", "SELECT * FROM t WHERE v > 10", null),
            ("UPDATE", "UPDATE t SET w = 5 WHERE v <= 500", "SELECT count(*) FROM t WHERE w = 5"),
            ("DELETE", "DELETE FROM t WHERE v <= 500", "SELECT count(*) FROM t"),
            ("serial INSERT", "INSERT INTO t (v) VALUES (60)", "SELECT last_value FROM t_id_seq"),
            ("nextval", "SELECT nextval('s')", "SELECT last_value FROM s"),
            ("volatile function", "SELECT f_ins()", "SELECT count(*) FROM side"),
            ("trigger", "INSERT INTO t2 VALUES (2)", "SELECT count(*) FROM side"),
            ("division by zero", "SELECT 1 / 0", null),
        ];
        foreach (var (name, sql, check) in actual)
        {
            var before = check is null ? null : await Scalar(db, check);
            var outcome = await Explain(db, "BEGIN", $"EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) {sql}");
            var after = check is null ? "" : $" | check: {before} -> {await Scalar(db, check)}";
            Console.WriteLine($"{name,-22} {outcome}{after}");
        }

        Console.WriteLine();
        Console.WriteLine("== C. Other");
        Console.WriteLine($"{"ANALYZE in READ ONLY tx",-30} {await Explain(db, "BEGIN TRANSACTION READ ONLY", "EXPLAIN (ANALYZE, FORMAT JSON) UPDATE t SET w = 6")}");
        Console.WriteLine($"{"ANALYZE, statement_timeout 1s",-30} {await Explain(db, "BEGIN; SET LOCAL statement_timeout = 1000", "EXPLAIN (ANALYZE, FORMAT JSON) SELECT pg_sleep(3)")}");
        Console.WriteLine($"{"GENERIC_PLAN with $1 (16+)",-30} {await Explain(db, "BEGIN TRANSACTION READ ONLY", "EXPLAIN (GENERIC_PLAN, FORMAT JSON) SELECT * FROM t WHERE id = $1")}");
        var ro = new NpgsqlConnectionStringBuilder(db) { Username = "s3_ro", Password = "s3-spike-pass" }.ConnectionString;
        Console.WriteLine($"{"SELECT-only role, UPDATE",-30} {await Explain(ro, "BEGIN TRANSACTION READ ONLY", "EXPLAIN (FORMAT JSON) UPDATE t SET w = 7")}");
        Console.WriteLine($"{"big plan (join of 12)",-30} {await Explain(db, "BEGIN TRANSACTION READ ONLY", "EXPLAIN (FORMAT JSON) SELECT * FROM t a " + string.Concat(Enumerable.Range(1, 11).Select(i => $"JOIN t t{i} ON t{i}.id = a.id ")) + "WHERE a.v < 50")}");
    }

    private static async Task<string> Explain(string cs, string begin, string sql)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        var notices = new List<string>();
        c.Notice += (_, e) => notices.Add(e.Notice.MessageText);
        // With SQL rewriting off, one command is one statement.
        foreach (var part in begin.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) await Exec(c, part);
        string outcome;
        try
        {
            await using var cmd = new NpgsqlCommand(sql, c);
            await using var r = await cmd.ExecuteReaderAsync();
            var parts = new List<string>();
            do
            {
                while (await r.ReadAsync())
                {
                    var text = r.GetValue(0).ToString()!;
                    parts.Add(r.GetDataTypeName(0) == "json" ? Describe(text) : $"text row '{Text.Short(text, 40)}'");
                }
            }
            while (await r.NextResultAsync());
            outcome = string.Join(", ", parts);
        }
        catch (PostgresException e)
        {
            outcome = $"error {e.SqlState}: {Text.Short(e.MessageText, 80)} [state {c.FullState}, inner {e.InnerException?.GetType().Name}]";
        }
        catch (NpgsqlException e)
        {
            outcome = $"client: {Text.Short(e.Message, 80)}";
        }
        try
        {
            await Exec(c, "ROLLBACK");
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
        {
            outcome += $"; rollback: {Text.Short(e.Message, 40)}";
        }
        return notices.Count == 0 ? outcome : $"{outcome} notices [{string.Join(" / ", notices)}]";
    }

    private static string Describe(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement[0];
        var plan = root.GetProperty("Plan");
        var actual = plan.TryGetProperty("Actual Rows", out var rows) ? $" actual rows {rows}" : "";
        return $"json {json.Length / 1024.0:0.0}k, {Count(plan)} nodes, top '{plan.GetProperty("Node Type").GetString()}'{actual}, keys [{string.Join(",", root.EnumerateObject().Select(p => p.Name))}]";
    }

    private static int Count(JsonElement node) =>
        1 + (node.TryGetProperty("Plans", out var plans) ? plans.EnumerateArray().Sum(Count) : 0);

    private static async Task Exec(NpgsqlConnection c, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> Scalar(string cs, string sql)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        return (await cmd.ExecuteScalarAsync())?.ToString() ?? "null";
    }
}
