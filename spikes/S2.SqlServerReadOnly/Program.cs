// Spike S2: run each statement the way layer 2 would (BeginTransaction, the statement, Rollback) and see whether it fails,
// and whether anything it did is still there after the rollback. Only for a scratch container: some statements change
// server-wide state on purpose.
using Microsoft.Data.SqlClient;

var cs = args[0];
if (args.Contains("--escape-check"))
{
    await EscapeCheck.Run(cs);
    return;
}
const string Db = "s2";

await Exec(cs, $"IF DB_ID('{Db}') IS NOT NULL BEGIN ALTER DATABASE [{Db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Db}]; END; CREATE DATABASE [{Db}];");
var dbCs = new SqlConnectionStringBuilder(cs) { InitialCatalog = Db }.ConnectionString;
await Exec(dbCs, """
    CREATE TABLE dbo.t (id int IDENTITY(1,1) PRIMARY KEY, v int);
    CREATE SEQUENCE dbo.s START WITH 1;
    CREATE TABLE dbo.audit_trg (n int);
    CREATE TABLE dbo.t2 (v int);
    """);
await Exec(dbCs, "CREATE TRIGGER dbo.t2_ins ON dbo.t2 AFTER INSERT AS BEGIN INSERT dbo.audit_trg VALUES (1); END;");

// name, statement, check after the rollback (a query whose single value is printed), or null.
(string Name, string Sql, string? Check)[] cases =
[
    ("INSERT", "INSERT dbo.t (v) VALUES (1)", "SELECT COUNT(*) FROM dbo.t"),
    ("identity after INSERT", "INSERT dbo.t (v) VALUES (1)", "SELECT IDENT_CURRENT('dbo.t')"),
    ("sequence NEXT VALUE", "SELECT NEXT VALUE FOR dbo.s", "SELECT current_value FROM sys.sequences WHERE name = 's'"),
    ("UPDATE STATISTICS", "UPDATE STATISTICS dbo.t", null),
    ("TRUNCATE", "TRUNCATE TABLE dbo.t", null),
    ("DROP TABLE", "DROP TABLE dbo.t2", "SELECT COUNT(*) FROM sys.tables WHERE name = 't2'"),
    ("CREATE INDEX", "CREATE INDEX ix_v ON dbo.t (v)", "SELECT COUNT(*) FROM sys.indexes WHERE name = 'ix_v'"),
    ("SELECT INTO", "SELECT * INTO dbo.t_copy FROM dbo.t", "SELECT COUNT(*) FROM sys.tables WHERE name = 't_copy'"),
    ("trigger side table", "INSERT dbo.t2 VALUES (1)", "SELECT COUNT(*) FROM dbo.audit_trg"),
    ("COMMIT inside the batch", "COMMIT; INSERT dbo.t (v) VALUES (42)", "SELECT COUNT(*) FROM dbo.t WHERE v = 42"),
    ("COMMIT then BEGIN TRAN", "COMMIT; INSERT dbo.t (v) VALUES (43); BEGIN TRAN", "SELECT COUNT(*) FROM dbo.t WHERE v = 43"),
    ("ROLLBACK inside the batch", "ROLLBACK; INSERT dbo.t (v) VALUES (44)", "SELECT COUNT(*) FROM dbo.t WHERE v = 44"),
    ("SET IMPLICIT_TRANSACTIONS", "SET IMPLICIT_TRANSACTIONS OFF; INSERT dbo.t (v) VALUES (45)", "SELECT COUNT(*) FROM dbo.t WHERE v = 45"),
    ("EXEC dynamic INSERT", "EXEC('INSERT dbo.t (v) VALUES (46)')", "SELECT COUNT(*) FROM dbo.t WHERE v = 46"),
    ("sp_executesql INSERT", "EXEC sp_executesql N'INSERT dbo.t (v) VALUES (47)'", "SELECT COUNT(*) FROM dbo.t WHERE v = 47"),
    ("CREATE DATABASE", "CREATE DATABASE s2_other", "SELECT COUNT(*) FROM sys.databases WHERE name = 's2_other'"),
    ("ALTER DATABASE", "ALTER DATABASE CURRENT SET RECOVERY SIMPLE", null),
    ("BACKUP DATABASE", "BACKUP DATABASE s2 TO DISK = '/tmp/s2.bak'", null),
    ("CREATE FULLTEXT CATALOG", "CREATE FULLTEXT CATALOG ftc", null),
    ("CREATE LOGIN", "CREATE LOGIN s2_login WITH PASSWORD = 'S2-Spike-Pass-1!'", "SELECT COUNT(*) FROM sys.server_principals WHERE name = 's2_login'"),
    ("sp_configure + RECONFIGURE", "EXEC sp_configure 'show advanced options', 1; RECONFIGURE", "SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = 'show advanced options'"),
    ("DBCC FREEPROCCACHE", "DBCC FREEPROCCACHE", null),
    ("DBCC DROPCLEANBUFFERS", "DBCC DROPCLEANBUFFERS", null),
    ("CHECKPOINT", "CHECKPOINT", null),
    ("KILL (own spid)", "DECLARE @s nvarchar(20) = N'KILL ' + CAST(@@SPID AS nvarchar(10)); EXEC(@s)", null),
    ("xp_cmdshell", "EXEC xp_cmdshell 'whoami'", null),
    ("OPENROWSET", "SELECT * FROM OPENROWSET('SQLNCLI', 'Server=.;Trusted_Connection=yes;', 'SELECT 1')", null),
    ("WAITFOR 1s", "WAITFOR DELAY '00:00:01'", null),
    ("SELECT", "SELECT TOP 1 name FROM sys.objects", null),
];

foreach (var (name, sql, check) in cases)
{
    string outcome;
    await using (var conn = new SqlConnection(dbCs))
    {
        await conn.OpenAsync();
        var tx = conn.BeginTransaction();
        try
        {
            await using var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = 10 };
            await using var r = await cmd.ExecuteReaderAsync();
            do { while (await r.ReadAsync()) { } } while (await r.NextResultAsync());
            outcome = "ran";
        }
        catch (SqlException e)
        {
            outcome = $"error {e.Number}: {Short(e.Message)}";
        }
        try
        {
            tx.Rollback();
            outcome += "; rolled back";
        }
        catch (Exception e)
        {
            outcome += $"; rollback failed: {Short(e.Message)}";
        }
    }
    var after = check is null ? "" : $" | after: {await Scalar(dbCs, check)}";
    Console.WriteLine($"{name,-28} {outcome}{after}");
}

// ApplicationIntent=ReadOnly against a server with no availability group.
var ro = new SqlConnectionStringBuilder(dbCs) { ApplicationIntent = ApplicationIntent.ReadOnly }.ConnectionString;
try
{
    await Exec(ro, "INSERT dbo.t (v) VALUES (99)");
    Console.WriteLine($"ApplicationIntent=ReadOnly    INSERT ran (no AG) | rows with v=99: {await Scalar(dbCs, "SELECT COUNT(*) FROM dbo.t WHERE v = 99")}");
}
catch (SqlException e)
{
    Console.WriteLine($"ApplicationIntent=ReadOnly    error {e.Number}: {Short(e.Message)}");
}
return;

static string Short(string m)
{
    var s = m.ReplaceLineEndings(" ");
    return s.Length > 110 ? s[..110] + "…" : s;
}

static async Task Exec(string cs, string sql)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 60 };
    await cmd.ExecuteNonQueryAsync();
}

static async Task<string> Scalar(string cs, string sql)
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
        return $"check failed: {Short(e.Message)}";
    }
}
