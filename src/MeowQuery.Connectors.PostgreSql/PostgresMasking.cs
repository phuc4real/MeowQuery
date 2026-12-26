using MeowQuery.Core.Masking;
using Npgsql;

namespace MeowQuery.Connectors.PostgreSql;

/// <summary>Reads what strict masking needs of the database (FR-10.5), and keeps it until something there changes.</summary>
internal sealed class PostgresMasking
{
    /// <summary>Every change of a catalog row gives it a new xmin. The session's own temporary tables are part of the answer.</summary>
    private const string Stamp = """
        SELECT concat_ws('/', (SELECT count(*) || ',' || sum(xmin::text::bigint) FROM pg_catalog.pg_class WHERE oid >= 16384), (SELECT count(*) || ',' || sum(xmin::text::bigint) FROM pg_catalog.pg_attribute WHERE attrelid >= 16384),
            (SELECT count(*) || ',' || sum(xmin::text::bigint) FROM pg_catalog.pg_rewrite WHERE oid >= 16384), (SELECT count(*) || ',' || sum(xmin::text::bigint) FROM pg_catalog.pg_proc WHERE oid >= 16384),
            (SELECT count(*) || ',' || sum(xmin::text::bigint) FROM pg_catalog.pg_inherits),
            (SELECT count(*) || ',' || sum(xmin::text::bigint) FROM pg_catalog.pg_namespace WHERE oid >= 16384), pg_catalog.pg_my_temp_schema(), current_user)
        """;

    private const string Schemas = "n.nspname NOT IN ('pg_catalog', 'information_schema', 'pg_toast') AND NOT pg_catalog.pg_is_other_temp_schema(n.oid)";

    private static readonly string[] Catalog =
    [
        $"""
        SELECT c.oid, n.nspname::text, c.relname::text, c.relkind IN ('v', 'm'), CASE WHEN c.relkind IN ('v', 'm') THEN pg_catalog.pg_get_viewdef(c.oid) END, c.relpersistence = 't'
        FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f') AND {Schemas}
        """,
        $"""
        SELECT a.attrelid, a.attname::text, CASE WHEN a.attgenerated <> '' THEN pg_catalog.pg_get_expr(d.adbin, d.adrelid) END
        FROM pg_catalog.pg_attribute a JOIN pg_catalog.pg_class c ON c.oid = a.attrelid JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
        WHERE a.attnum > 0 AND NOT a.attisdropped AND c.relkind IN ('r', 'p', 'v', 'm', 'f') AND {Schemas} ORDER BY a.attrelid, a.attnum
        """,
        "SELECT i.inhrelid, n.nspname::text, c.relname::text FROM pg_catalog.pg_inherits i JOIN pg_catalog.pg_class c ON c.oid = i.inhparent JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace",
        $"""
        SELECT n.nspname::text, p.proname::text, CASE WHEN p.prokind = 'a' THEN (SELECT concat_ws(' ', a.aggtransfn, a.aggfinalfn) FROM pg_catalog.pg_aggregate a WHERE a.aggfnoid = p.oid) ELSE pg_catalog.pg_get_functiondef(p.oid) END
        FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
        WHERE {Schemas} AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend d WHERE d.classid = 'pg_catalog.pg_proc'::regclass AND d.objid = p.oid AND d.deptype = 'e')
        """,
        "SELECT conname::text FROM pg_catalog.pg_constraint UNION SELECT relname::text FROM pg_catalog.pg_class WHERE relkind IN ('i', 'I') AND oid >= 16384",
    ];

    private volatile Known? _known;

    public async Task<MaskedDatabase> ReadAsync(NpgsqlConnection connection, StrictMasking strict, CancellationToken ct)
    {
        string stamp;
        await using (var command = new NpgsqlCommand(Stamp, connection) { CommandTimeout = 0 }) stamp = (string)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        if (_known is { } known && known.Stamp == stamp) return known.Database;

        var relations = new Dictionary<uint, DbRelation>();
        var columns = new Dictionary<uint, List<DbColumn>>();
        var bases = new Dictionary<uint, List<(string, string)>>();
        var routines = new List<DbRoutine>();
        var names = new List<string>();
        await using (var batch = new NpgsqlBatch(connection) { Timeout = 0 })
        {
            foreach (var sql in Catalog) batch.BatchCommands.Add(new NpgsqlBatchCommand(sql));
            await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await EachAsync(r =>
            {
                var id = r.GetFieldValue<uint>(0);
                relations[id] = new DbRelation(r.GetString(1), r.GetString(2), columns[id] = []) { IsView = r.GetBoolean(3), Definition = Text(r, 4), IsTemporary = r.GetBoolean(5), Bases = bases[id] = [] };
            }).ConfigureAwait(false);
            await EachAsync(r => { if (columns.TryGetValue(r.GetFieldValue<uint>(0), out var list)) list.Add(new DbColumn(r.GetString(1), Text(r, 2))); }).ConfigureAwait(false);
            await EachAsync(r => { if (bases.TryGetValue(r.GetFieldValue<uint>(0), out var list)) list.Add((r.GetString(1), r.GetString(2))); }).ConfigureAwait(false);
            await EachAsync(r => routines.Add(new DbRoutine(r.GetString(0), r.GetString(1), Text(r, 2)))).ConfigureAwait(false);
            await EachAsync(r => names.Add(r.GetString(0))).ConfigureAwait(false);

            async Task EachAsync(Action<NpgsqlDataReader> read)
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false)) read(reader);
                await reader.NextResultAsync(ct).ConfigureAwait(false);
            }
        }
        var database = strict.Read(new DbCatalog([.. relations.Values], routines) { OtherNames = names });
        _known = new Known(stamp, database);
        return database;

        static string? Text(NpgsqlDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
    }

    private sealed record Known(string Stamp, MaskedDatabase Database);
}
