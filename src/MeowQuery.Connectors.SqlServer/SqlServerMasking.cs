using MeowQuery.Core.Masking;
using Microsoft.Data.SqlClient;

namespace MeowQuery.Connectors.SqlServer;

/// <summary>Reads what strict masking needs of the current database (FR-10.5), and keeps it until something there changes.</summary>
internal sealed class SqlServerMasking
{
    /// <summary>Each metadata batch runs through sp_executesql (it carries a parameter), so a SET in it reverts when the batch ends and
    /// never reaches the user's own session: SET ROWCOUNT/TEXTSIZE override the user's, which would cut the answer short, and
    /// LOCK_TIMEOUT bounds the wait so another session's uncommitted DDL on sys.objects can't block every strict call (spike D12).</summary>
    private const string Plain = "SET ROWCOUNT 0; SET TEXTSIZE -1; SET LOCK_TIMEOUT 3000; ";

    private const string Stamp = Plain + """
        SELECT CONCAT(DB_ID(), '/', COUNT_BIG(*), '/', CONVERT(varchar(30), MAX(o.modify_date), 126), '/', CHECKSUM_AGG(CHECKSUM(o.name, o.schema_id)), '/',
            (SELECT COUNT(*) FROM sys.databases), '/', (SELECT COUNT(*) FROM sys.servers), '/', USER_ID()) AS stamp
        FROM sys.objects o WHERE @x = 1
        """;

    private const string Catalog = Plain + """
        SELECT o.object_id, SCHEMA_NAME(o.schema_id), o.name, RTRIM(o.type), m.definition, SCHEMA_NAME(b.schema_id), b.name, y.base_object_name,
            CAST(CASE WHEN y.object_id IS NOT NULL AND (PARSENAME(y.base_object_name, 4) IS NOT NULL OR PARSENAME(y.base_object_name, 3) <> DB_NAME()) THEN 1 ELSE 0 END AS bit),
            PARSENAME(y.base_object_name, 2), PARSENAME(y.base_object_name, 1)
        FROM sys.objects o LEFT JOIN sys.sql_modules m ON m.object_id = o.object_id LEFT JOIN sys.synonyms y ON y.object_id = o.object_id
            LEFT JOIN sys.tables b ON b.history_table_id = o.object_id
        WHERE o.is_ms_shipped = 0 AND @x = 1 AND o.type NOT IN ('TR', 'TA');
        SELECT c.object_id, c.name, k.definition, c.is_hidden FROM sys.columns c JOIN sys.objects o ON o.object_id = c.object_id
            LEFT JOIN sys.computed_columns k ON k.object_id = c.object_id AND k.column_id = c.column_id
        WHERE o.is_ms_shipped = 0 AND o.type IN ('U', 'V') ORDER BY c.object_id, c.column_id;
        SELECT name FROM sys.databases WHERE name <> DB_NAME() UNION SELECT name FROM sys.servers;
        SELECT name FROM sys.indexes WHERE name IS NOT NULL AND object_id > 100;
        """;

    /// <summary>SQL Server's error for a lock request that ran past SET LOCK_TIMEOUT.</summary>
    private const int LockTimeout = 1222;

    private volatile Known? _known;

    /// <summary>Null when the session doesn't run what it is asked: the user's own SET SHOWPLAN or NOEXEC. Then nothing else of the
    /// call runs either.</summary>
    public async Task<MaskedDatabase?> ReadAsync(SqlConnection connection, SqlTransaction? transaction, StrictMasking strict, CancellationToken ct)
    {
        try
        {
            string? stamp = null;
            await using (var command = Command(Stamp))
            await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
                if (reader.FieldCount == 1 && reader.GetName(0) == "stamp" && await reader.ReadAsync(ct).ConfigureAwait(false)) stamp = reader.GetString(0);
            if (stamp is null) return null;
            if (_known is { } known && known.Stamp == stamp) return known.Database;

            var relations = new Dictionary<int, DbRelation>();
            var routines = new List<DbRoutine>();
            var names = new List<string>();
            var elsewhere = new List<string>();
            var links = new List<string>();
            var columns = new Dictionary<int, List<DbColumn>>();
            await using (var command = Command(Catalog))
            await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var (id, schema, name, definition) = (reader.GetInt32(0), Text(1) ?? "", reader.GetString(2), Text(4));
                    switch (reader.GetString(3))
                    {
                        case "U" or "V":
                            columns[id] = [];
                            relations[id] = new DbRelation(schema, name, columns[id]) { IsView = reader.GetString(3) == "V", Definition = definition, Bases = Text(6) is { } main ? [(Text(5) ?? "", main)] : [] };
                            break;
                        case "SN" when reader.GetBoolean(8) || Text(10) is null:
                            links.Add(name);
                            break;
                        case "SN":
                            // It can stand for a table or for a routine.
                            relations[id] = new DbRelation(schema, name, []) { IsSynonym = true, Bases = [(Text(9) ?? "dbo", Text(10)!)] };
                            routines.Add(new DbRoutine(schema, name, Text(10)));
                            break;
                        case "P" or "PC" or "X" or "RF" or "FN" or "IF" or "TF" or "FS" or "FT" or "AF":
                            routines.Add(new DbRoutine(schema, name, definition));
                            break;
                        default:
                            names.Add(name);
                            break;
                    }

                    string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
                }
                await reader.NextResultAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    if (columns.TryGetValue(reader.GetInt32(0), out var list)) list.Add(new DbColumn(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetBoolean(3)));
                await reader.NextResultAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false)) elsewhere.Add(reader.GetString(0));
                await reader.NextResultAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false)) names.Add(reader.GetString(0));
            }
            var database = strict.Read(new DbCatalog([.. relations.Values], routines) { Elsewhere = elsewhere, Links = links, OtherNames = names });
            _known = new Known(stamp, database);
            return database;
        }
        catch (SqlException e) when (e.Number == LockTimeout)
        {
            // Another session holds uncommitted DDL on sys.objects, so the metadata read timed out instead of blocking the whole call
            // (spike D12). Reuse the catalog last read if we have one; with none, refuse (null) rather than run a strict call against a
            // catalog we couldn't read.
            return _known?.Database;
        }

        SqlCommand Command(string sql) => new(sql, connection, transaction) { CommandTimeout = 0, Parameters = { new SqlParameter("@x", 1) } };
    }

    private sealed record Known(string Stamp, MaskedDatabase Database);
}
