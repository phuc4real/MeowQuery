using System.Data;
using MeowQuery.Core.Connectors;
using Microsoft.Data.SqlClient;

namespace MeowQuery.Connectors.SqlServer;

/// <summary><c>search_objects</c> from the <c>sys</c> catalogs, which show a login only what it may see.</summary>
internal static class SqlServerCatalog
{
    private const string Like = "COLLATE Latin1_General_100_CI_AS LIKE @pattern";
    private const string InSchema = "(@schema IS NULL OR s.name COLLATE Latin1_General_100_CI_AS = @schema)";
    private const string InTable = "(@table IS NULL OR o.name COLLATE Latin1_General_100_CI_AS = @table)";

    private const string ColumnFields = """
        c.name, t.name, t.is_user_defined, c.max_length, c.precision, c.scale, c.is_nullable, COALESCE(d.definition, cc.definition),
            (SELECT CAST(value AS nvarchar(4000)) FROM sys.extended_properties WHERE class = 1 AND major_id = c.object_id AND minor_id = c.column_id AND name = N'MS_Description')
        """;

    private const string ColumnJoins = """
        JOIN sys.types t ON t.user_type_id = c.user_type_id
        LEFT JOIN sys.default_constraints d ON d.object_id = c.default_object_id
        LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
        """;

    /// <summary>Key columns in order. Only rowstore and hash indexes (1, 2, 7) have a key; for the others (XML, spatial, columnstore), all columns.</summary>
    private const string IndexColumns = """
        JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND (ic.key_ordinal > 0 OR i.type NOT IN (1, 2, 7))
        JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        """;

    public static async Task<SearchResult> SearchAsync(SqlConnection connection, SearchRequest request, CancellationToken ct)
    {
        var objects = request.Type switch
        {
            ObjectType.Column => await ColumnsAsync(connection, request, ct).ConfigureAwait(false),
            ObjectType.Index => await IndexesAsync(connection, request, ct).ConfigureAwait(false),
            _ => await ObjectsAsync(connection, request, ct).ConfigureAwait(false),
        };
        return objects.Count > request.Limit ? new SearchResult(objects.Take(request.Limit).ToList(), true) : new SearchResult(objects, false);
    }

    private static async Task<List<DbObject>> ObjectsAsync(SqlConnection connection, SearchRequest request, CancellationToken ct)
    {
        if (request.Type == ObjectType.Schema)
        {
            // From 16384 on are the schemas of the fixed roles.
            return await ReadAsync(connection, request, $"""
                SELECT TOP (@take) s.name, (SELECT CAST(value AS nvarchar(4000)) FROM sys.extended_properties WHERE class = 3 AND major_id = s.schema_id AND minor_id = 0 AND name = N'MS_Description')
                FROM sys.schemas s
                WHERE s.schema_id < 16384 AND s.name NOT IN (N'sys', N'INFORMATION_SCHEMA', N'guest') AND s.name {Like} AND {InSchema}
                ORDER BY s.name
                """, r => new DbObject(r.GetString(0)) { Comment = Text(r, 1) }, ct).ConfigureAwait(false);
        }

        var types = request.Type switch
        {
            ObjectType.Table => "'U'",
            ObjectType.View => "'V'",
            ObjectType.Procedure => "'P', 'PC'",
            _ => "'FN', 'IF', 'TF', 'FS', 'FT', 'AF'",
        };
        var page = $"""
            SELECT TOP (@take) o.object_id, o.name, s.name AS schema_name
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.type IN ({types}) AND o.is_ms_shipped = 0 AND o.name {Like} AND {InSchema}
            ORDER BY s.name, o.name, o.object_id
            """;
        // sys.partitions, not sys.dm_db_partition_stats: that one needs VIEW DATABASE STATE, which a read-only login lacks.
        var found = await ReadAsync(connection, request, request.Detail == DetailLevel.Names
            ? $"WITH p AS ({page}) SELECT object_id, name, schema_name FROM p ORDER BY schema_name, name, object_id"
            : $"""
                WITH p AS ({page})
                SELECT p.object_id, p.name, p.schema_name,
                    (SELECT COUNT(*) FROM sys.columns c WHERE c.object_id = p.object_id),
                    (SELECT SUM(x.rows) FROM sys.partitions x WHERE x.object_id = p.object_id AND x.index_id IN (0, 1)),
                    (SELECT CAST(value AS nvarchar(4000)) FROM sys.extended_properties WHERE class = 1 AND major_id = p.object_id AND minor_id = 0 AND name = N'MS_Description')
                FROM p ORDER BY p.schema_name, p.name, p.object_id
                """,
            r => (Id: r.GetInt32(0), Object: new DbObject(r.GetString(1))
            {
                Schema = r.GetString(2),
                ColumnCount = r.FieldCount > 3 ? r.GetInt32(3) : null,
                RowCount = r.FieldCount > 3 && request.Type == ObjectType.Table && !r.IsDBNull(4) ? r.GetInt64(4) : null,
                Comment = r.FieldCount > 3 ? Text(r, 5) : null,
            }), ct).ConfigureAwait(false);
        if (request.Detail != DetailLevel.Full || request.Type is not (ObjectType.Table or ObjectType.View)) return found.Select(f => f.Object).ToList();

        var columns = (await ReadAsync(connection, request, $"""
            WITH p AS ({page})
            SELECT {ColumnFields}, c.object_id
            FROM p JOIN sys.columns c ON c.object_id = p.object_id {ColumnJoins}
            ORDER BY c.object_id, c.column_id
            """, r => (Id: r.GetInt32(9), Column: Column(r, 0)), ct).ConfigureAwait(false)).ToLookup(c => c.Id, c => c.Column);
        var indexes = (await ReadAsync(connection, request, $"""
            WITH p AS ({page})
            SELECT i.object_id, i.index_id, i.name, i.is_unique, i.is_primary_key, c.name
            FROM p JOIN sys.indexes i ON i.object_id = p.object_id AND i.type > 0 AND i.is_hypothetical = 0 {IndexColumns}
            ORDER BY i.object_id, i.index_id, ic.key_ordinal, ic.index_column_id
            """, r => (Id: r.GetInt32(0), Index: r.GetInt32(1), Name: r.GetString(2), Unique: r.GetBoolean(3), Primary: r.GetBoolean(4), Column: r.GetString(5)), ct).ConfigureAwait(false))
            .GroupBy(i => (i.Id, i.Index))
            .ToLookup(g => g.Key.Id, g => new IndexInfo(g.First().Name, g.Select(i => i.Column).ToList(), g.First().Unique, g.First().Primary));
        return found.Select(f => f.Object with { Columns = columns[f.Id].ToList(), Indexes = indexes[f.Id].ToList() }).ToList();
    }

    private static Task<List<DbObject>> ColumnsAsync(SqlConnection connection, SearchRequest request, CancellationToken ct) => ReadAsync(connection, request, $"""
        SELECT TOP (@take) {ColumnFields}, s.name, o.name
        FROM sys.columns c JOIN sys.objects o ON o.object_id = c.object_id JOIN sys.schemas s ON s.schema_id = o.schema_id {ColumnJoins}
        WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0 AND c.name {Like} AND {InSchema} AND {InTable}
        ORDER BY s.name, o.name, c.column_id
        """, r => new DbObject(r.GetString(0)) { Schema = r.GetString(9), Table = r.GetString(10), Column = Column(r, 0) }, ct);

    private static async Task<List<DbObject>> IndexesAsync(SqlConnection connection, SearchRequest request, CancellationToken ct) =>
        (await ReadAsync(connection, request, $"""
            WITH i AS (
                SELECT TOP (@take) i.object_id, i.index_id, i.name, i.type, i.is_unique, i.is_primary_key, s.name AS schema_name, o.name AS table_name
                FROM sys.indexes i JOIN sys.objects o ON o.object_id = i.object_id JOIN sys.schemas s ON s.schema_id = o.schema_id
                WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0 AND i.type > 0 AND i.is_hypothetical = 0 AND i.name {Like} AND {InSchema} AND {InTable}
                ORDER BY s.name, o.name, i.index_id)
            SELECT i.object_id, i.index_id, i.name, i.is_unique, i.is_primary_key, i.schema_name, i.table_name, c.name
            FROM i {IndexColumns}
            ORDER BY i.schema_name, i.table_name, i.index_id, ic.key_ordinal, ic.index_column_id
            """, r => (Key: (r.GetInt32(0), r.GetInt32(1)), Name: r.GetString(2), Unique: r.GetBoolean(3), Primary: r.GetBoolean(4), Schema: r.GetString(5), Table: r.GetString(6), Column: r.GetString(7)), ct).ConfigureAwait(false))
        .GroupBy(i => i.Key)
        .Select(g => (First: g.First(), Columns: g.Select(i => i.Column).ToList()))
        .Select(g => new DbObject(g.First.Name) { Schema = g.First.Schema, Table = g.First.Table, Index = new IndexInfo(g.First.Name, g.Columns, g.First.Unique, g.First.Primary) })
        .ToList();

    private static ColumnInfo Column(SqlDataReader r, int at)
    {
        var type = r.GetString(at + 1);
        var length = r.GetInt16(at + 3);
        var full = r.GetBoolean(at + 2) ? type : type switch
        {
            "nvarchar" or "nchar" => $"{type}({(length < 0 ? "max" : length / 2)})",
            "varchar" or "char" or "varbinary" or "binary" => $"{type}({(length < 0 ? "max" : length)})",
            "decimal" or "numeric" => $"{type}({r.GetByte(at + 4)},{r.GetByte(at + 5)})",
            "datetime2" or "datetimeoffset" or "time" => $"{type}({r.GetByte(at + 5)})",
            _ => type,
        };
        return new ColumnInfo(r.GetString(at), full, r.GetBoolean(at + 6), Text(r, at + 7), Text(r, at + 8));
    }

    private static string? Text(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static async Task<List<T>> ReadAsync<T>(SqlConnection connection, SearchRequest request, string sql, Func<SqlDataReader, T> read, CancellationToken ct)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.Add("@pattern", SqlDbType.NVarChar, 4000).Value = request.Pattern;
        command.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = (object?)request.Schema ?? DBNull.Value;
        command.Parameters.Add("@table", SqlDbType.NVarChar, 128).Value = (object?)request.Table ?? DBNull.Value;
        command.Parameters.Add("@take", SqlDbType.Int).Value = request.Limit + 1;
        var rows = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) rows.Add(read(reader));
        return rows;
    }
}
