using MeowQuery.Core.Connectors;
using MeowQuery.Core.Masking;
using Microsoft.Data.Sqlite;

namespace MeowQuery.Connectors.Sqlite;

/// <summary><c>search_objects</c> from SQLite's own pragmas, for the one schema <c>main</c>. There are no comments, procedures or
/// functions, and no row counts: an exact one would read the whole table.</summary>
internal static class SqliteCatalog
{
    private const string Schema = "main";

    private const string Tables = "SELECT name, type, ncol FROM pragma_table_list WHERE schema = 'main' AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\'";

    /// <summary>Hidden 1 is a hidden column of a virtual table; 2 and 3 are generated ones.</summary>
    private const string ColumnFields = "c.name, c.type, c.\"notnull\", c.dflt_value, c.pk, (SELECT count(*) FROM pragma_table_xinfo(t.name, 'main') WHERE pk > 0)";

    public static SearchResult Search(SqliteConnection connection, SearchRequest request)
    {
        if (request.Schema is not null && !request.Schema.Equals(Schema, StringComparison.OrdinalIgnoreCase)) return new SearchResult([], false);
        var objects = request.Type switch
        {
            ObjectType.Schema => Read("SELECT $schema WHERE $schema LIKE $pattern", r => new DbObject(r.GetString(0))),
            ObjectType.Table or ObjectType.View => Relations(),
            ObjectType.Column => Read($"""
                SELECT {ColumnFields}, t.name FROM ({Tables} AND type <> 'shadow') t JOIN pragma_table_xinfo(t.name, 'main') c
                WHERE c.hidden <> 1 AND c.name LIKE $pattern AND ($table IS NULL OR t.name = $table COLLATE NOCASE) ORDER BY t.name, c.cid LIMIT $limit
                """, r => new DbObject(r.GetString(0)) { Schema = Schema, Table = r.GetString(6), Column = Column(r) }),
            ObjectType.Index => Read($"""
                SELECT i.name, i."unique", i.origin, t.name FROM ({Tables} AND type <> 'shadow') t JOIN pragma_index_list(t.name, 'main') i
                WHERE i.name LIKE $pattern AND ($table IS NULL OR t.name = $table COLLATE NOCASE) ORDER BY t.name, i.name LIMIT $limit
                """, r => new DbObject(r.GetString(0)) { Schema = Schema, Table = r.GetString(3), Index = Index(r) }),
            _ => [],
        };
        return objects.Count > request.Limit ? new SearchResult(objects.Take(request.Limit).ToList(), true) : new SearchResult(objects, false);

        List<DbObject> Relations()
        {
            var types = request.Type == ObjectType.Table ? "'table', 'virtual'" : "'view'";
            var found = Read($"{Tables} AND type IN ({types}) AND name LIKE $pattern ORDER BY name LIMIT $limit",
                r => new DbObject(r.GetString(0)) { Schema = Schema, ColumnCount = r.GetInt32(2) });
            if (request.Detail != DetailLevel.Full) return found;
            return found.Select(o => o with
            {
                Columns = Query(connection, $"SELECT {ColumnFields} FROM (SELECT $name AS name) t JOIN pragma_table_xinfo(t.name, 'main') c WHERE c.hidden <> 1 ORDER BY c.cid", Column, ("$name", o.Name)),
                Indexes = Query(connection, "SELECT name, \"unique\", origin FROM pragma_index_list($name, 'main') ORDER BY name", Index, ("$name", o.Name)),
            }).ToList();
        }

        List<DbObject> Read(string sql, Func<SqliteDataReader, DbObject> read) =>
            Query(connection, sql, read, ("$pattern", request.Pattern), ("$schema", Schema), ("$table", request.Table), ("$limit", request.Limit + 1));

        IndexInfo Index(SqliteDataReader r) => new(r.GetString(0),
            Query(connection, "SELECT name FROM pragma_index_xinfo($name, 'main') WHERE key = 1 ORDER BY seqno", c => c.IsDBNull(0) ? "<expression>" : c.GetString(0), ("$name", r.GetString(0))),
            r.GetBoolean(1), r.GetString(2) == "pk");
    }

    /// <summary>What strict masking needs (FR-10.5), of every database that is attached. Read for each call: it costs little.</summary>
    public static DbCatalog ForMasking(SqliteConnection connection)
    {
        var relations = new List<DbRelation>();
        var names = new List<string>();
        foreach (var schema in Query(connection, "SELECT name FROM pragma_database_list", r => r.GetString(0)))
        {
            var quoted = $"\"{schema.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
            var found = Query(connection, $"SELECT name, type, sql FROM {quoted}.{(schema == "temp" ? "sqlite_temp_schema" : "sqlite_schema")}",
                r => (Name: r.GetString(0), Type: r.GetString(1), Sql: r.IsDBNull(2) ? null : r.GetString(2)));
            var types = Query(connection, "SELECT name, type FROM pragma_table_list WHERE schema = $schema", r => (Name: r.GetString(0), Type: r.GetString(1)), ("$schema", schema))
                .ToLookup(t => t.Name, t => t.Type);
            var columns = Query(connection, "SELECT m.name, c.name, c.hidden FROM pragma_table_list m JOIN pragma_table_xinfo(m.name, m.schema) c WHERE m.schema = $schema AND m.type <> 'view' ORDER BY m.name, c.cid",
                r => (Table: r.GetString(0), Name: r.GetString(1), Hidden: r.GetInt32(2)), ("$schema", schema)).ToLookup(c => c.Table);
            names.AddRange(found.Where(f => f.Type is "index" or "trigger").Select(f => f.Name));
            foreach (var (name, type, sql) in found.Where(f => f.Type is "table" or "view"))
            {
                var shadow = types[name].Contains("shadow");
                var own = type == "view" ? ViewColumns(schema, name) : columns[name].ToList();
                // There is no telling a generated column's expression apart from the rest, so any column in it counts.
                relations.Add(new DbRelation(schema, name, own.Select(c => new DbColumn(c.Name, c.Hidden is 2 or 3 ? string.Join(' ', own.Where(o => o.Hidden is not (2 or 3)).Select(o => $"\"{o.Name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"")) : null, c.Hidden == 1)).ToList())
                {
                    IsView = type == "view", Definition = sql, IsTemporary = schema == "temp", IsShadow = shadow,
                    Bases = shadow ? [.. found.Where(f => types[f.Name].Contains("virtual") && name.StartsWith(f.Name + "_", StringComparison.OrdinalIgnoreCase)).Select(f => (schema, f.Name))] : [],
                });
            }
        }
        return new DbCatalog(relations, []) { OtherNames = names };

        // A view of a table that is gone is an error, but only for who reads it.
        List<(string Table, string Name, int Hidden)> ViewColumns(string schema, string view)
        {
            try
            {
                return Query(connection, "SELECT name, hidden FROM pragma_table_xinfo($view, $schema) ORDER BY cid", r => (view, r.GetString(0), r.GetInt32(1)), ("$view", view), ("$schema", schema));
            }
            catch (SqliteException)
            {
                return [];
            }
        }
    }

    /// <summary>The views' names, as SQL may write them.</summary>
    public static HashSet<string> Views(SqliteConnection connection) =>
        new(Query(connection, "SELECT name FROM sqlite_schema WHERE type = 'view' UNION SELECT name FROM sqlite_temp_schema WHERE type = 'view'", r => r.GetString(0)), StringComparer.OrdinalIgnoreCase);

    /// <summary>An INTEGER PRIMARY KEY is the row's own number: never NULL, and with no index to show that it is the key.</summary>
    private static ColumnInfo Column(SqliteDataReader r)
    {
        var type = r.GetString(1);
        var rowId = r.GetInt32(4) > 0 && r.GetInt32(5) == 1 && type.Equals("INTEGER", StringComparison.OrdinalIgnoreCase);
        return new ColumnInfo(r.GetString(0), rowId ? "INTEGER PRIMARY KEY" : type, !rowId && !r.GetBoolean(2), r.IsDBNull(3) ? null : r.GetString(3), null);
    }

    private static List<T> Query<T>(SqliteConnection connection, string sql, Func<SqliteDataReader, T> read, params (string Name, object? Value)[] parameters)
    {
        using var command = new SqliteCommand(sql, connection);
        foreach (var (name, value) in parameters)
            if (sql.Contains(name, StringComparison.Ordinal)) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(read(reader));
        return rows;
    }
}
