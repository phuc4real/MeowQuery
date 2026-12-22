// Spike S2, second part: which check, read on the same connection before the rollback, sees that the user's SQL left
// MeowQuery's transaction. Runs as sa and as a db_datareader-only login. Only for a scratch container.
using Microsoft.Data.SqlClient;

internal static class EscapeCheck
{
    private const string Probe = "SELECT @@TRANCOUNT, CURRENT_TRANSACTION_ID()";

    private static readonly (string Name, string Sql)[] Cases =
    [
        ("SELECT", "SELECT TOP 1 name FROM sys.objects"),
        ("INSERT", "INSERT dbo.e (v) VALUES (1)"),
        ("nested BEGIN/COMMIT", "BEGIN TRAN; INSERT dbo.e (v) VALUES (2); COMMIT"),
        ("SAVE + ROLLBACK to savepoint", "SAVE TRAN s; INSERT dbo.e (v) VALUES (3); ROLLBACK TRAN s"),
        ("COMMIT; INSERT", "COMMIT; INSERT dbo.e (v) VALUES (4)"),
        ("COMMIT; INSERT; BEGIN TRAN", "COMMIT; INSERT dbo.e (v) VALUES (5); BEGIN TRAN"),
        ("ROLLBACK; INSERT; BEGIN TRAN", "ROLLBACK; INSERT dbo.e (v) VALUES (6); BEGIN TRAN"),
        ("EXEC COMMIT; INSERT; BEGIN", "EXEC('COMMIT; INSERT dbo.e (v) VALUES (7); BEGIN TRAN')"),
        ("IMPLICIT_TRANSACTIONS escape", "COMMIT; SET IMPLICIT_TRANSACTIONS ON; INSERT dbo.e (v) VALUES (8); COMMIT; SELECT * FROM dbo.e"),
        ("error: divide by zero", "SELECT 1/0"),
        ("error: conversion", "SELECT CAST('a' AS int)"),
        ("error: missing table", "SELECT * FROM dbo.nope"),
        ("error: XACT_ABORT", "SET XACT_ABORT ON; SELECT 1/0"),
        ("COMMIT; BEGIN; then error", "COMMIT; INSERT dbo.e (v) VALUES (9); BEGIN TRAN; SELECT 1/0"),
    ];

    public static async Task Run(string cs)
    {
        var db = "s2e";
        var readerPassword = "Rd-" + Guid.NewGuid().ToString("N") + "-A1";
        await Exec(cs, $"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END; CREATE DATABASE [{db}];");
        var saCs = new SqlConnectionStringBuilder(cs) { InitialCatalog = db }.ConnectionString;
        await Exec(saCs, "CREATE TABLE dbo.e (v int)");
        await Exec(saCs, $"IF SUSER_ID('s2_reader') IS NOT NULL DROP LOGIN s2_reader; CREATE LOGIN s2_reader WITH PASSWORD = '{readerPassword}'; CREATE USER s2_reader FOR LOGIN s2_reader; ALTER ROLE db_datareader ADD MEMBER s2_reader;");
        var readerCs = new SqlConnectionStringBuilder(saCs) { UserID = "s2_reader", Password = readerPassword }.ConnectionString;

        foreach (var (who, target) in new[] { ("sa", saCs), ("db_datareader", readerCs) })
        {
            Console.WriteLine($"--- {who}");
            foreach (var (name, sql) in Cases)
                Console.WriteLine($"{name,-30} {await One(target, sql)}");
        }

        await using var c = new SqlConnection(saCs);
        await c.OpenAsync();
        await using var saved = new SqlCommand("SELECT STRING_AGG(CAST(v AS varchar(9)), ',') WITHIN GROUP (ORDER BY v) FROM dbo.e", c);
        Console.WriteLine($"rows saved: {await saved.ExecuteScalarAsync()}");
    }

    private static async Task<string> One(string cs, string sql)
    {
        await using var conn = new SqlConnection(new SqlConnectionStringBuilder(cs) { Pooling = false }.ConnectionString);
        await conn.OpenAsync();
        var tx = conn.BeginTransaction();
        var before = await Read(conn, tx);
        var error = "ok";
        try
        {
            await using var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = 10 };
            await using var r = await cmd.ExecuteReaderAsync();
            do { while (await r.ReadAsync()) { } } while (await r.NextResultAsync());
        }
        catch (SqlException e) { error = $"error {e.Number}"; }

        string check;
        try
        {
            var after = await Read(conn, tx);
            check = $"trancount {after.Count}, id {(after.Id == before.Id ? "same" : "CHANGED")}";
        }
        catch (Exception e) { check = $"probe with tx threw {e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}"; }
        return $"{error,-11} | {check}";
    }

    private static async Task<(int Count, long Id)> Read(SqlConnection conn, SqlTransaction tx)
    {
        await using var cmd = new SqlCommand(Probe, conn, tx);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return (r.GetInt32(0), r.GetInt64(1));
    }

    private static async Task Exec(string cs, string sql)
    {
        await using var c = new SqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 60 };
        await cmd.ExecuteNonQueryAsync();
    }
}
