using System.Diagnostics;
using Microsoft.Data.SqlClient;

internal static class SqlServerProbe
{
    private const string Db = "s3";
    private const string PlanColumn = "Microsoft SQL Server 2005 XML Showplan";

    public static async Task Run(string cs)
    {
        await Exec(cs, $"IF DB_ID('{Db}') IS NOT NULL BEGIN ALTER DATABASE [{Db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Db}]; END; CREATE DATABASE [{Db}];");
        var db = new SqlConnectionStringBuilder(cs) { InitialCatalog = Db }.ConnectionString;
        await Exec(db, """
            CREATE TABLE dbo.t (id int IDENTITY(1,1) PRIMARY KEY, v int, w int);
            INSERT dbo.t (v, w) SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), 1 FROM sys.all_objects a CROSS JOIN sys.all_objects b;
            CREATE SEQUENCE dbo.s START WITH 1;
            CREATE TABLE dbo.audit_trg (n int);
            CREATE TABLE dbo.t2 (v int);
            CREATE TABLE dbo.guarded (v int);
            INSERT dbo.guarded VALUES (1);
            """);
        await Exec(db, "SELECT NEXT VALUE FOR dbo.s;");
        await Exec(db, "CREATE TRIGGER dbo.t2_ins ON dbo.t2 AFTER INSERT AS BEGIN INSERT dbo.audit_trg VALUES (1); END;");
        await Exec(db, "CREATE TRIGGER dbo.guarded_del ON dbo.guarded INSTEAD OF DELETE AS BEGIN THROW 50001, 'no deletes', 1; END;");
        await Exec(db, "CREATE PROCEDURE dbo.p_ins AS INSERT dbo.t (v) VALUES (-1);");
        await Exec(db, "CREATE FUNCTION dbo.f_one() RETURNS int AS BEGIN RETURN 1; END;");
        await Exec(cs, """
            IF SUSER_ID('s3_ro') IS NOT NULL DROP LOGIN s3_ro;
            IF SUSER_ID('s3_ro_sp') IS NOT NULL DROP LOGIN s3_ro_sp;
            CREATE LOGIN s3_ro WITH PASSWORD = 'S3-Spike-Pass-1!', CHECK_POLICY = OFF;
            CREATE LOGIN s3_ro_sp WITH PASSWORD = 'S3-Spike-Pass-1!', CHECK_POLICY = OFF;
            """);
        await Exec(db, """
            CREATE USER s3_ro FOR LOGIN s3_ro; ALTER ROLE db_datareader ADD MEMBER s3_ro;
            CREATE USER s3_ro_sp FOR LOGIN s3_ro_sp; ALTER ROLE db_datareader ADD MEMBER s3_ro_sp; GRANT SHOWPLAN TO s3_ro_sp;
            """);

        Console.WriteLine("== A. Estimated plan: BeginTransaction, SET SHOWPLAN_XML ON, the SQL, SET SHOWPLAN_XML OFF, checks, Rollback (sa)");
        (string Name, string Sql, string? Check)[] cases =
        [
            ("SELECT", "SELECT TOP 5 * FROM dbo.t WHERE v > 10", null),
            ("two SELECTs", "SELECT 1 AS a; SELECT TOP 1 * FROM dbo.t", null),
            ("INSERT", "INSERT dbo.t (v) VALUES (42)", "SELECT COUNT(*) FROM dbo.t WHERE v = 42"),
            ("INSERT identity", "INSERT dbo.t (v) VALUES (43)", "SELECT IDENT_CURRENT('dbo.t')"),
            ("UPDATE", "UPDATE dbo.t SET w = 2 WHERE v < 100", "SELECT COUNT(*) FROM dbo.t WHERE w = 2"),
            ("DELETE", "DELETE dbo.t WHERE v < 100", "SELECT COUNT(*) FROM dbo.t"),
            ("MERGE", "MERGE dbo.t AS d USING (SELECT 1 AS v) s ON d.v = s.v WHEN MATCHED THEN UPDATE SET w = 3;", "SELECT COUNT(*) FROM dbo.t WHERE w = 3"),
            ("INSERT … OUTPUT", "INSERT dbo.t (v) OUTPUT inserted.id VALUES (44)", "SELECT COUNT(*) FROM dbo.t WHERE v = 44"),
            ("NEXT VALUE FOR", "SELECT NEXT VALUE FOR dbo.s", "SELECT CAST(current_value AS int) FROM sys.sequences WHERE name = 's'"),
            ("trigger table", "INSERT dbo.t2 VALUES (1)", "SELECT COUNT(*) FROM dbo.audit_trg"),
            ("INSTEAD OF trigger THROW", "DELETE dbo.guarded", "SELECT COUNT(*) FROM dbo.guarded"),
            ("EXEC procedure", "EXEC dbo.p_ins", "SELECT COUNT(*) FROM dbo.t WHERE v = -1"),
            ("EXEC('…')", "EXEC('INSERT dbo.t (v) VALUES (45)')", "SELECT COUNT(*) FROM dbo.t WHERE v = 45"),
            ("sp_executesql", "EXEC sp_executesql N'INSERT dbo.t (v) VALUES (46)'", "SELECT COUNT(*) FROM dbo.t WHERE v = 46"),
            ("COMMIT; INSERT", "COMMIT; INSERT dbo.t (v) VALUES (47)", "SELECT COUNT(*) FROM dbo.t WHERE v = 47"),
            ("ROLLBACK; INSERT", "ROLLBACK; INSERT dbo.t (v) VALUES (48)", "SELECT COUNT(*) FROM dbo.t WHERE v = 48"),
            ("BEGIN TRAN … COMMIT", "BEGIN TRAN; INSERT dbo.t (v) VALUES (49); COMMIT", "SELECT COUNT(*) FROM dbo.t WHERE v = 49"),
            ("SHOWPLAN OFF; INSERT", "SET SHOWPLAN_XML OFF; INSERT dbo.t (v) VALUES (50)", "SELECT COUNT(*) FROM dbo.t WHERE v = 50"),
            ("SHOWPLAN OFF alone", "SET SHOWPLAN_XML OFF", null),
            ("SET IMPLICIT_TRANSACTIONS", "SET IMPLICIT_TRANSACTIONS ON; SELECT 1 AS a", null),
            ("SET XACT_ABORT ON", "SET XACT_ABORT ON", null),
            ("SET NOCOUNT ON", "SET NOCOUNT ON; SELECT 1 AS a", null),
            ("USE master", "USE master; SELECT 1 AS a", null),
            ("CREATE TABLE", "CREATE TABLE dbo.newt (a int)", "SELECT COUNT(*) FROM sys.tables WHERE name = 'newt'"),
            ("#temp in batch", "CREATE TABLE #x (a int); INSERT #x VALUES (1); SELECT * FROM #x", null),
            ("DECLARE + SELECT", "DECLARE @x int = 5; SELECT * FROM dbo.t WHERE id = @x", null),
            ("variable assigned", "DECLARE @x int; SET @x = 5; SELECT @x AS x", null),
            ("WAITFOR 2 s", "WAITFOR DELAY '00:00:02'", null),
            ("RAISERROR 16", "RAISERROR('boom', 16, 1)", null),
            ("PRINT", "PRINT 'hello'", null),
            ("TRUNCATE", "TRUNCATE TABLE dbo.t2", null),
            ("SELECT INTO", "SELECT * INTO dbo.t_copy FROM dbo.t", "SELECT COUNT(*) FROM sys.tables WHERE name = 't_copy'"),
            ("UPDATE STATISTICS", "UPDATE STATISTICS dbo.t", "SELECT CONVERT(varchar(30), STATS_DATE(OBJECT_ID('dbo.t'), 1), 121)"),
            ("auto-created stats", "SELECT * FROM dbo.t WHERE w = 7", "SELECT COUNT(*) FROM sys.stats WHERE object_id = OBJECT_ID('dbo.t') AND auto_created = 1"),
            ("DBCC FREEPROCCACHE", "DBCC FREEPROCCACHE", null),
            ("CHECKPOINT", "CHECKPOINT", null),
            ("scalar UDF", "SELECT dbo.f_one() AS one", null),
            ("CURRENT_TRANSACTION_ID", "SELECT CURRENT_TRANSACTION_ID() AS id", null),
            ("syntax error", "SELEC 1", null),
            ("missing table", "SELECT * FROM dbo.nope", null),
        ];
        foreach (var (name, sql, check) in cases)
        {
            var before = check is null ? null : await Scalar(db, check);
            var outcome = await Estimated(db, sql);
            var after = check is null ? "" : $" | check: {before} -> {await Scalar(db, check)}";
            Console.WriteLine($"{name,-26} {outcome}{after}");
        }

        Console.WriteLine();
        Console.WriteLine("== B. Permissions");
        var ro = Login(db, "s3_ro");
        var roSp = Login(db, "s3_ro_sp");
        Console.WriteLine($"{"datareader, SELECT",-34} {await Estimated(ro, "SELECT TOP 1 * FROM dbo.t")}");
        Console.WriteLine($"{"datareader+SHOWPLAN, SELECT",-34} {await Estimated(roSp, "SELECT TOP 1 * FROM dbo.t")}");
        Console.WriteLine($"{"datareader+SHOWPLAN, UPDATE",-34} {await Estimated(roSp, "UPDATE dbo.t SET w = 9 WHERE v = 1")}");
        Console.WriteLine($"{"datareader+SHOWPLAN, INSERT",-34} {await Estimated(roSp, "INSERT dbo.t (v) VALUES (1)")}");
        Console.WriteLine($"{"datareader+SHOWPLAN, analyze SELECT",-34} {await Actual(roSp, "SELECT TOP 3 * FROM dbo.t")}");
        Console.WriteLine($"{"datareader, analyze SELECT",-34} {await Actual(ro, "SELECT TOP 3 * FROM dbo.t")}");

        Console.WriteLine();
        Console.WriteLine("== C. Pool: SHOWPLAN left on, connection closed, next one from the pool");
        var pooled = new SqlConnectionStringBuilder(db) { MaxPoolSize = 1, ApplicationName = "s3-pool" }.ConnectionString;
        await using (var c = new SqlConnection(pooled))
        {
            await c.OpenAsync();
            await using var on = new SqlCommand("SET SHOWPLAN_XML ON", c);
            await on.ExecuteNonQueryAsync();
        }
        await using (var c = new SqlConnection(pooled))
        {
            await c.OpenAsync();
            await using var q = new SqlCommand("SELECT 1 AS a", c);
            await using var r = await q.ExecuteReaderAsync();
            await r.ReadAsync();
            Console.WriteLine($"next call's SELECT 1 gives column '{r.GetName(0)}', value '{Text.Short(r.GetValue(0).ToString()!, 40)}'");
        }
        await using (var c = new SqlConnection(pooled))
        {
            await c.OpenAsync();
            await using (var on = new SqlCommand("SET SHOWPLAN_XML ON", c)) await on.ExecuteNonQueryAsync();
            var tx = c.BeginTransaction();
            await using var q = new SqlCommand("SELECT @@TRANCOUNT AS n", c, tx);
            await using var r = await q.ExecuteReaderAsync();
            await r.ReadAsync();
            Console.WriteLine($"BeginTransaction after SHOWPLAN ON: ok; SELECT @@TRANCOUNT gives column '{r.GetName(0)}'");
        }

        Console.WriteLine();
        Console.WriteLine("== D. Actual plan: BeginTransaction, SET STATISTICS XML ON, the SQL (rows read and dropped), OFF, checks, Rollback (sa)");
        (string Name, string Sql, string? Check)[] actual =
        [
            ("SELECT 10000 rows", "SELECT * FROM dbo.t", null),
            ("SELECT TOP 5", "SELECT TOP 5 * FROM dbo.t ORDER BY v DESC", null),
            ("UPDATE", "UPDATE dbo.t SET w = 5 WHERE v <= 500", "SELECT COUNT(*) FROM dbo.t WHERE w = 5"),
            ("DELETE", "DELETE dbo.t WHERE v <= 500", "SELECT COUNT(*) FROM dbo.t"),
            ("INSERT identity", "INSERT dbo.t (v) VALUES (60)", "SELECT IDENT_CURRENT('dbo.t')"),
            ("NEXT VALUE FOR", "SELECT NEXT VALUE FOR dbo.s AS n", "SELECT CAST(current_value AS int) FROM sys.sequences WHERE name = 's'"),
            ("trigger table", "INSERT dbo.t2 VALUES (2)", "SELECT COUNT(*) FROM dbo.audit_trg"),
            ("INSTEAD OF trigger THROW", "DELETE dbo.guarded", "SELECT COUNT(*) FROM dbo.guarded"),
            ("scalar UDF", "SELECT TOP 3 dbo.f_one() AS one FROM dbo.t", null),
            ("divide by zero", "SELECT 1 / 0 AS x", null),
        ];
        foreach (var (name, sql, check) in actual)
        {
            var before = check is null ? null : await Scalar(db, check);
            var outcome = await Actual(db, sql);
            var after = check is null ? "" : $" | check: {before} -> {await Scalar(db, check)}";
            Console.WriteLine($"{name,-26} {outcome}{after}");
        }
    }

    private static string Login(string db, string user) =>
        new SqlConnectionStringBuilder(db) { UserID = user, Password = "S3-Spike-Pass-1!", Pooling = false }.ConnectionString;

    /// <summary>Layer 2 and SHOWPLAN as explain_sql would use them. Reports result sets, the transaction before and after, session state after.</summary>
    private static async Task<string> Estimated(string cs, string sql)
    {
        await using var c = new SqlConnection(new SqlConnectionStringBuilder(cs) { Pooling = false }.ConnectionString);
        await c.OpenAsync();
        var messages = new List<string>();
        c.InfoMessage += (_, e) => messages.Add(e.Message);
        var tx = c.BeginTransaction();
        var (id, _) = await Tx(c, tx);
        var sw = Stopwatch.StartNew();
        string ran;
        try
        {
            await using (var on = new SqlCommand("SET SHOWPLAN_XML ON", c, tx)) await on.ExecuteNonQueryAsync();
        }
        catch (SqlException e)
        {
            return $"SHOWPLAN ON: error {e.Number}: {Text.Short(e.Message)}";
        }
        try
        {
            ran = await ReadAll(c, tx, sql);
        }
        catch (SqlException e)
        {
            ran = $"error {e.Number}: {Text.Short(e.Message, 80)}";
        }
        catch (InvalidOperationException e)
        {
            ran = $"client: {Text.Short(e.Message, 80)}";
        }
        var elapsed = sw.ElapsedMilliseconds;
        string state;
        try
        {
            await using (var off = new SqlCommand("SET SHOWPLAN_XML OFF", c, tx.Connection is null ? null : tx)) await off.ExecuteNonQueryAsync();
            var (now, count) = await Tx(c, tx.Connection is null ? null : tx);
            await using var s = new SqlCommand("SELECT DB_NAME(), @@OPTIONS", c, tx.Connection is null ? null : tx);
            await using var r = await s.ExecuteReaderAsync();
            await r.ReadAsync();
            var opts = r.GetInt32(1);
            state = $"tx {(now == id ? "same" : "CHANGED")} trancount {count}, db {r.GetString(0)}, implicit {(opts & 2) != 0}, xact_abort {(opts & 16384) != 0}, nocount {(opts & 512) != 0}";
        }
        catch (Exception e) when (e is SqlException or InvalidOperationException)
        {
            state = $"after: {Text.Short(e.Message, 60)}";
        }
        try
        {
            if (tx.Connection is not null) tx.Rollback();
        }
        catch (Exception e) when (e is SqlException or InvalidOperationException)
        {
            state += $"; rollback: {Text.Short(e.Message, 40)}";
        }
        var msg = messages.Count == 0 ? "" : $" msgs [{Text.Short(string.Join(" / ", messages), 60)}]";
        return $"{ran} ({elapsed} ms){msg} || {state}";
    }

    private static async Task<string> Actual(string cs, string sql)
    {
        await using var c = new SqlConnection(new SqlConnectionStringBuilder(cs) { Pooling = false }.ConnectionString);
        await c.OpenAsync();
        var tx = c.BeginTransaction();
        var (id, _) = await Tx(c, tx);
        string ran;
        try
        {
            await using (var on = new SqlCommand("SET STATISTICS XML ON", c, tx)) await on.ExecuteNonQueryAsync();
            ran = await ReadAll(c, tx, sql);
        }
        catch (SqlException e)
        {
            ran = $"error {e.Number}: {Text.Short(e.Message, 80)}";
        }
        string state;
        try
        {
            var live = tx.Connection is null ? null : tx;
            await using (var off = new SqlCommand("SET STATISTICS XML OFF", c, live)) await off.ExecuteNonQueryAsync();
            var (now, count) = await Tx(c, live);
            state = $"tx {(now == id ? "same" : "CHANGED")} trancount {count}";
            if (live is not null) live.Rollback();
        }
        catch (Exception e) when (e is SqlException or InvalidOperationException)
        {
            state = $"after: {Text.Short(e.Message, 60)}";
        }
        return $"{ran} || {state}";
    }

    /// <summary>Every result set: plan ones by their column name, others as row counts.</summary>
    private static async Task<string> ReadAll(SqlConnection c, SqlTransaction? tx, string sql)
    {
        await using var cmd = new SqlCommand(sql, c, tx) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync();
        var parts = new List<string>();
        do
        {
            if (r.FieldCount == 0) continue;
            if (r.FieldCount == 1 && r.GetName(0) == PlanColumn)
            {
                while (await r.ReadAsync())
                {
                    var xml = r.GetString(0);
                    var actualRows = xml.Contains("ActualRows=", StringComparison.Ordinal);
                    parts.Add($"plan {xml.Length / 1024.0:0.0}k{(actualRows ? " actual" : "")} [{Statements(xml)}]");
                }
                continue;
            }
            var rows = 0;
            while (await r.ReadAsync()) rows++;
            parts.Add($"rows {rows} ({r.GetName(0)})");
        }
        while (await r.NextResultAsync());
        return parts.Count == 0 ? "no result sets" : string.Join(", ", parts);
    }

    /// <summary>The StatementType attributes in a showplan, to see which statements it covers.</summary>
    private static string Statements(string xml)
    {
        var types = new List<string>();
        var at = 0;
        while ((at = xml.IndexOf("StatementType=\"", at, StringComparison.Ordinal)) >= 0)
        {
            at += 15;
            types.Add(xml[at..xml.IndexOf('"', at)]);
        }
        return string.Join(";", types);
    }

    private static async Task<(long Id, int Count)> Tx(SqlConnection c, SqlTransaction? tx)
    {
        await using var cmd = new SqlCommand("SELECT CURRENT_TRANSACTION_ID(), @@TRANCOUNT", c, tx);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return (r.GetInt64(0), r.GetInt32(1));
    }

    private static async Task Exec(string cs, string sql)
    {
        await using var c = new SqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 60 };
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> Scalar(string cs, string sql)
    {
        try
        {
            await using var c = new SqlConnection(cs);
            await c.OpenAsync();
            await using var cmd = new SqlCommand(sql, c);
            return (await cmd.ExecuteScalarAsync())?.ToString() ?? "null";
        }
        catch (SqlException e)
        {
            return $"check failed: {Text.Short(e.Message)}";
        }
    }
}
