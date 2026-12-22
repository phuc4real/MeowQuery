// Spike S3: what runs while SQL Server builds an estimated plan (SET SHOWPLAN_XML ON), what STATISTICS XML gives for an
// actual plan in a rolled-back transaction, and the same questions for PostgreSQL's EXPLAIN. Only for scratch containers:
// some statements change server-wide state on purpose.
if (args.Length < 2)
{
    Console.WriteLine("s3 mssql|pg \"<connection string>\"");
    return 1;
}
if (args[0] == "mssql") await SqlServerProbe.Run(args[1]);
else await PostgresProbe.Run(args[1]);
return 0;

internal static class Text
{
    public static string Short(string m, int max = 110)
    {
        var s = m.ReplaceLineEndings(" ");
        return s.Length > max ? s[..max] + "…" : s;
    }
}
