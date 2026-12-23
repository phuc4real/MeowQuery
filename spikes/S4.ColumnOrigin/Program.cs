// Spike S4: three ways to learn a result column's origin on SQL Server, and what Npgsql's GetColumnSchema gives and costs.
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Npgsql;

(string Name, string Sql)[] mssql =
[
    ("plain", "SELECT TOP 1 email, phone FROM sales.customers"),
    ("alias", "SELECT TOP 1 email AS e, c.phone p FROM sales.customers c"),
    ("star", "SELECT TOP 1 * FROM hr.departments"),
    ("join", "SELECT TOP 1 c.email AS e, o.status AS s FROM sales.orders o JOIN sales.customers c ON c.customer_id = o.customer_id"),
    ("cte", "WITH x AS (SELECT email AS e FROM sales.customers) SELECT TOP 1 e AS z FROM x"),
    ("subquery", "SELECT TOP 1 z FROM (SELECT email AS z FROM sales.customers) q"),
    ("union", "SELECT email AS e FROM sales.customers WHERE customer_id = 1 UNION ALL SELECT email FROM hr.employees WHERE employee_id = 1"),
    ("union all, email second", "SELECT N'x' AS e UNION ALL SELECT email FROM hr.employees WHERE employee_id = 1"),
    ("expression", "SELECT TOP 1 UPPER(email) AS e, email + '' FROM sales.customers"),
    ("group by", "SELECT TOP 1 email AS e, COUNT(*) AS n FROM sales.customers GROUP BY email"),
    ("distinct", "SELECT DISTINCT TOP 1 email AS e FROM sales.customers"),
    ("max", "SELECT MAX(email) AS e FROM sales.customers"),
    ("view", "SELECT TOP 1 customer_name AS e, city FROM sales.v_order_summary"),
    ("temp table", "SELECT TOP 1 a AS b FROM #t"),
    ("scalar subquery", "SELECT (SELECT TOP 1 email FROM sales.customers) AS e"),
    ("sp_help", "EXEC sp_help 'sales.customers'"),
];
await using (var c = new SqlConnection(args[0]))
{
    await c.OpenAsync();
    await using (var t = new SqlCommand("CREATE TABLE #t (a int); INSERT #t VALUES (1)", c)) await t.ExecuteNonQueryAsync();
    foreach (var (name, sql) in mssql)
    {
        Console.WriteLine($"-- {name}");
        foreach (var behavior in new[] { CommandBehavior.Default, CommandBehavior.KeyInfo })
        {
            await using var cmd = new SqlCommand(sql, c);
            await using var r = await cmd.ExecuteReaderAsync(behavior);
            Console.WriteLine($"   {behavior,-8} fields {r.FieldCount}/{r.VisibleFieldCount}: {Schema(await r.GetColumnSchemaAsync())}");
        }
        foreach (var mode in new[] { 1, 2 })
        {
            await using var d = new SqlCommand("SELECT is_hidden, name, source_schema, source_table, source_column, error_number FROM sys.dm_exec_describe_first_result_set(@s, NULL, @m) ORDER BY column_ordinal", c);
            d.Parameters.AddWithValue("@s", sql);
            d.Parameters.AddWithValue("@m", mode);
            var sw = Stopwatch.StartNew();
            await using var r = await d.ExecuteReaderAsync();
            var parts = new List<string>();
            while (await r.ReadAsync()) parts.Add(r[5] is int e ? $"error {e}" : $"{(r[0] is true ? "hidden " : "")}{r[1]}<-{r[2]}.{r[3]}.{r[4]}");
            Console.WriteLine($"   describe{mode} {sw.Elapsed.TotalMilliseconds:0.0} ms: {string.Join(", ", parts)}");
        }
    }
}

AppContext.SetSwitch("Npgsql.EnableSqlRewriting", false);
await using var pg = new NpgsqlConnection(args[1]);
await pg.OpenAsync();
foreach (var s in new[] { "DROP TABLE IF EXISTS customers CASCADE", "CREATE TABLE customers (id int primary key, email text, phone text)", "INSERT INTO customers VALUES (1, 'a@b.c', '1')",
    "CREATE VIEW v AS SELECT id, email AS mail, phone FROM customers", "CREATE TEMP TABLE tt AS SELECT email FROM customers" })
    await new NpgsqlCommand(s, pg).ExecuteNonQueryAsync();
foreach (var sql in new[] { "SELECT email AS e, phone FROM customers", "WITH x AS (SELECT email AS e FROM customers) SELECT e AS z FROM x", "SELECT z FROM (SELECT email AS z FROM customers) q",
    "SELECT email AS e FROM customers UNION ALL SELECT phone FROM customers", "SELECT upper(email) AS e FROM customers", "SELECT mail AS e, phone FROM v", "SELECT email AS e FROM tt",
    "SELECT DISTINCT email AS e FROM customers", "SELECT email AS e, count(*) FROM customers GROUP BY email", "UPDATE customers SET phone = '2' RETURNING email AS e" })
{
    await using var cmd = new NpgsqlCommand(sql, pg) { AllResultTypesAreUnknown = true };
    await using var r = await cmd.ExecuteReaderAsync();
    var sw = Stopwatch.StartNew();
    var schema = await r.GetColumnSchemaAsync();
    Console.WriteLine($"pg {sw.Elapsed.TotalMilliseconds:0.0} ms: {sql}\n   {Schema(schema)} oids {string.Join(",", schema.Cast<Npgsql.Schema.NpgsqlDbColumn>().Select(x => $"{x.TableOID}/{x.ColumnAttributeNumber}"))}");
}

static string Schema(IEnumerable<DbColumn> columns) => string.Join(", ", columns.Select(c => $"{(c.IsHidden is true ? "hidden " : "")}{c.ColumnName}<-{c.BaseSchemaName}.{c.BaseTableName}.{c.BaseColumnName}"));
