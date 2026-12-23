using Microsoft.Data.Sqlite; using SQLitePCL;
var file = Path.Combine(Path.GetTempPath(), "s6-" + Guid.NewGuid().ToString("N") + ".db");
SqliteConnection Open(SqliteOpenMode m) { var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = m, Pooling = false }.ConnectionString); c.Open(); return c; }
string Try(SqliteConnection c, string sql) { try { using var k = c.CreateCommand(); k.CommandText = sql; k.CommandTimeout = 1; using var r = k.ExecuteReader(); var o = new List<string>(); while (r.Read()) o.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "NULL" : r.GetValue(i)))); return $"ok fields={r.FieldCount} affected={r.RecordsAffected} rows=[{string.Join("; ", o.Take(8))}]"; } catch (Exception e) { return e.GetType().Name + " " + (e as SqliteException)?.SqliteErrorCode + ": " + e.Message; } }
void P(string l, string s) => Console.WriteLine($"{l,-34} {s}");
using (var w = Open(SqliteOpenMode.ReadWriteCreate)) {
  P("version", Try(w, "select sqlite_version()"));
  P("options", Try(w, "select group_concat(compile_options, ' ') from pragma_compile_options where compile_options like '%META%' or compile_options like '%DQS%' or compile_options like '%EXT%' or compile_options like '%TOKEN%'"));
  P("create", Try(w, "create table t(id integer primary key, v int, email text)"));
  P("insert", Try(w, "insert into t(v,email) values (1,'a@x'),(2,'b@x')"));
  P("ddl after dml", Try(w, "create table u(id int, v int)"));
  P("returning", Try(w, "insert into t(v) values (3) returning id"));
  P("view", Try(w, "create view vw as select email as e from t"));
  P("trigger", Try(w, "create trigger tr after insert on u begin insert into t(v) values (99); select 1; end"));
}
using (var r = Open(SqliteOpenMode.ReadOnly)) {
  P("query_only", Try(r, "pragma query_only=on"));
  P("ro insert", Try(r, "insert into t(v) values (9)"));
  P("ro explain insert", Try(r, "explain query plan insert into t(v) values (9)"));
  P("ro temp table", Try(r, "create temp table x(a)"));
  P("ro vacuum into", Try(r, $"vacuum into '{file}.v1'")); P("  file made", File.Exists(file + ".v1").ToString());
  P("ro attach new", Try(r, $"attach '{file}.v2' as z")); P("  file made", File.Exists(file + ".v2").ToString());
  P("query_only off", Try(r, "pragma query_only=off"));
  P("ro insert, query_only off", Try(r, "insert into t(v) values (9)"));
  raw.sqlite3_limit(r.Handle!, raw.SQLITE_LIMIT_ATTACHED, 0);
  P("limit: attach", Try(r, $"attach '{file}.v3' as y")); 
  P("limit: vacuum into", Try(r, $"vacuum into '{file}.v4'")); P("  file made", File.Exists(file + ".v4").ToString());
  P("load_extension", Try(r, "select load_extension('x')"));
  P("fts3_tokenizer", Try(r, "select fts3_tokenizer('simple')"));
  P("pragma fn in quotes", Try(r, "select * from 'pragma_user_version'"));
  P("pragma_journal_mode fn", Try(r, "select * from pragma_journal_mode('off')"));
  P("explain pragma", Try(r, "explain pragma query_only=on")); P("  query_only now", Try(r, "pragma query_only"));
  P("cr in comment", Try(r, "select 1 --\r +1"));
  P("comment no nest", Try(r, "select 1 /* /* */ + 1"));
  P("bracket", Try(r, "select 1 as [a]]"));
  P("tcl var", Try(r, "select $a('), 2"));
  P("two stmts", Try(r, "select 1; select 2"));
  P("param", Try(r, "select ?"));
  foreach (var q in new[] { "select e from vw", "select id as x from t union select email from t", "select upper(email) from t", "select x from (select email as x from t)", "with c as (select email q from t) select q from c", "select count(*) from t", "insert into t(v) select 5 where 0 returning email" }) {
    using var k = r.CreateCommand(); k.CommandText = q; try { using var rd = k.ExecuteReader(); var h = rd.Handle!; P("origin: " + q[..Math.Min(24,q.Length)], $"{raw.sqlite3_column_database_name(h,0).utf8_to_string()}.{raw.sqlite3_column_table_name(h,0).utf8_to_string()}.{raw.sqlite3_column_origin_name(h,0).utf8_to_string()} type={rd.GetDataTypeName(0)}"); } catch (Exception e) { P("origin", e.Message); } }
  P("table_list", Try(r, "select schema,name,type,ncol from pragma_table_list"));
  P("xinfo", Try(r, "select t.name, c.name, c.type, c.\"notnull\", c.pk from pragma_table_list t join pragma_table_xinfo(t.name, t.schema) c where t.schema='main' and t.type='table'"));
}
using (var c = Open(SqliteOpenMode.ReadWrite)) {
  using var cts = new CancellationTokenSource(500); var t = cts.Token; delegate_progress cb = _ => t.IsCancellationRequested ? 1 : 0;
  raw.sqlite3_progress_handler(c.Handle!, 1000, cb, null!);
  var sw = System.Diagnostics.Stopwatch.StartNew();
  P("progress cancel", Try(c, "with recursive c(x) as (select 1 union all select x+1 from c) select count(*) from c") + $" {sw.ElapsedMilliseconds} ms");
  raw.sqlite3_progress_handler(c.Handle!, 0, null!, null!);
  P("begin", Try(c, "begin")); P("autocommit", raw.sqlite3_get_autocommit(c.Handle!).ToString()); P("rollback", Try(c, "rollback")); P("autocommit", raw.sqlite3_get_autocommit(c.Handle!).ToString());
  P("begin immediate", Try(c, "begin immediate"));
  using var o = Open(SqliteOpenMode.ReadWrite); sw.Restart(); P("busy", Try(o, "insert into t(v) values (1)") + $" {sw.ElapsedMilliseconds} ms");
}
file += ".empty"; File.WriteAllBytes(file, []); using (var e = Open(SqliteOpenMode.ReadOnly)) P("empty file ro", Try(e, "select count(*) from sqlite_schema"));
File.WriteAllText(file, new string('x', 5000)); try { using var e = Open(SqliteOpenMode.ReadOnly); P("not a db", Try(e, "select count(*) from sqlite_schema")); } catch (Exception e) { P("not a db", e.Message); }
file += ".missing"; try { using var e = Open(SqliteOpenMode.ReadOnly); } catch (Exception e) { P("missing", e.Message); }
