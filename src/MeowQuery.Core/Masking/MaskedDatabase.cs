using System.Globalization;
using System.Text;
using MeowQuery.Core.Sql;

namespace MeowQuery.Core.Masking;

/// <summary>A column as SQL sees it. <paramref name="Mask"/> is null when it shows nothing that is masked.</summary>
internal sealed record MaskedColumn(string Name, ColumnMask? Mask, bool Hidden = false);

/// <summary>Which columns, views and routines of a database show masked data (FR-10.5). Worked out when a statement names them.
/// Whatever can't be read or followed counts as masked.</summary>
public sealed class MaskedDatabase
{
    /// <summary>What shows column values under other names (statistics, pages, the log, the SQL of others), gives a column another
    /// name, or runs SQL kept in a string.</summary>
    private static readonly HashSet<string> TSqlBlocked = Words(
        "dm_db_stats_histogram show_statistics fn_dblog fn_dump_dblog dm_exec_sql_text dm_exec_input_buffer dm_exec_cached_plans dm_exec_query_plan dm_exec_text_query_plan " +
        "dm_exec_query_statistics_xml dm_exec_query_plan_stats query_store_query_text query_store_plan syscacheobjects fn_get_sql fn_xe_file_target_read_file dm_xe_session_targets " +
        "fn_trace_gettable fn_get_audit_file dm_fts_index_keywords dm_fts_index_keywords_by_document dm_fts_index_keywords_by_property column_store_segments column_store_dictionaries " +
        "openquery openrowset opendatasource openxml sp_executesql sp_execute sp_sqlexec sp_prepare sp_prepexec sp_prepexecrpc sp_cursoropen sp_cursorprepare sp_cursorexecute sp_cursorprepexec " +
        "sp_execute_external_script sp_describe_first_result_set sp_msforeachtable sp_msforeachdb xp_cmdshell sp_rename sp_send_dbmail sp_add_jobstep");

    private static readonly HashSet<string> PostgresBlocked = Words(
        "pg_stats pg_statistic pg_stats_ext pg_stats_ext_exprs pg_statistic_ext_data pg_stat_activity pg_stat_get_activity pg_stat_get_backend_activity pg_stat_statements query_to_xml query_to_xmlschema query_to_xml_and_xmlschema " +
        "table_to_xml table_to_xml_and_xmlschema schema_to_xml schema_to_xml_and_xmlschema database_to_xml database_to_xml_and_xmlschema cursor_to_xml ts_stat ts_rewrite crosstab crosstab2 crosstab3 crosstab4 connectby xpath_table " +
        "get_raw_page heap_page_items heap_page_item_attrs bt_page_items gin_leafpage_items gist_page_items brin_page_items pg_get_wal_block_info pg_read_file pg_read_binary_file lo_get loread pg_largeobject " +
        "pg_logical_slot_get_changes pg_logical_slot_peek_changes pg_logical_slot_get_binary_changes pg_logical_slot_peek_binary_changes pg_mcv_list_items pg_toast");

    private static readonly HashSet<string> SqliteBlocked = Words("sqlite_stat3 sqlite_stat4 sqlite_dbpage fts3tokenize fts4aux fts5vocab");

    private readonly MaskingEngine _engine;
    private readonly DbCatalog _catalog;
    private readonly ILookup<string, DbRelation> _relations;
    private readonly ILookup<string, DbRoutine> _routines;
    private readonly HashSet<string> _elsewhere;
    private readonly HashSet<string> _links;
    private readonly HashSet<string> _schemas;
    private readonly HashSet<string> _blocked;
    private readonly Dictionary<DbRelation, IReadOnlyList<MaskedColumn>> _columns = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<DbRoutine, bool> _tainted = new(ReferenceEqualityComparer.Instance);

    /// <summary>The routines and views being worked out, the innermost last.</summary>
    private readonly List<object> _working = [];
    private readonly Dictionary<string, bool> _named = [];
    private readonly Lazy<HashSet<string>> _names;
    private readonly Lock _gate = new();

    internal MaskedDatabase(MaskingEngine engine, string source, SqlDialect dialect, DbCatalog catalog)
    {
        (_engine, Source, Dialect, _catalog) = (engine, source, dialect, catalog);
        _relations = catalog.Relations.ToLookup(r => Fold(r.Name));
        _routines = catalog.Routines.ToLookup(r => Fold(r.Name));
        _elsewhere = [.. catalog.Elsewhere.Select(Fold)];
        _links = [.. catalog.Links.Select(Fold)];
        _schemas = [.. catalog.Relations.Select(r => Fold(r.Schema))];
        _blocked = dialect.IsTSql ? TSqlBlocked : dialect.IsPostgres ? PostgresBlocked : SqliteBlocked;
        _names = new(() => [.. catalog.Relations.SelectMany(r => r.Columns.Select(c => c.Name).Append(r.Name).Append(r.Schema)).Concat(catalog.Routines.Select(r => r.Name)).Concat(catalog.OtherNames).Select(Fold)]);
        HasMasks = catalog.Relations.Any(r => r.Columns.Any(c => Own(r, c) is not null));
    }

    internal string Source { get; }

    internal SqlDialect Dialect { get; }

    /// <summary>A table or view has a masked column.</summary>
    internal bool HasMasks { get; }

    /// <summary>What the results of a statement show. Null when it names nothing that is masked, and then nothing was followed.</summary>
    /// <exception cref="ToolException">MASKING_VIOLATION.</exception>
    internal IReadOnlyList<MaskedResult>? Check(SqlStatement statement)
    {
        lock (_gate)
        {
            var tokens = SqlReader.Names(statement.Tokens, Dialect);
            if (Unreadable(tokens) is { } what) throw SqlReader.Violation($"'{what}' can show masked data in ways that MeowQuery can't follow, so strict masking refuses it.");
            // A routine whose body reads masked data could copy it into an unmasked column, out of a trigger say, where no later
            // statement names it for strict masking to catch. The body may be a string the lexer doesn't look into, so check it here
            // before the Touches gate (spike B8).
            if (HasMasks && CreatesRoutine(tokens) && HidesTokens(tokens))
                throw SqlReader.Violation("A function or procedure whose body reads masked data could copy it where it isn't masked, so strict masking refuses it.");
            if (!Touches(tokens)) return null;
            return new SqlReader(this, tokens, lenient: false).Script();
        }
    }

    internal bool Touched(SqlStatement statement)
    {
        lock (_gate) return Touches(SqlReader.Names(statement.Tokens, Dialect));
    }

    /// <summary>A CREATE or ALTER of a function or procedure, whose body is what B8 checks. A table, view, index or trigger is not one.</summary>
    private static bool CreatesRoutine(List<SqlToken> tokens)
    {
        if (tokens.Count == 0 || !(tokens[0].Is("CREATE") || tokens[0].Is("ALTER"))) return false;
        for (var i = 1; i < Math.Min(tokens.Count, 9); i++)
        {
            if (tokens[i].Is("FUNCTION") || tokens[i].Is("PROC") || tokens[i].Is("PROCEDURE")) return true;
            if (tokens[i].Is("TABLE") || tokens[i].Is("VIEW") || tokens[i].Is("INDEX") || tokens[i].Is("TRIGGER") || tokens[i].Is("RULE")) return false;
        }
        return false;
    }

    /// <summary>Whether a name in an error message is one that the message may show.</summary>
    internal bool IsName(string text) => _names.Value.Contains(Fold(text));

    /// <summary>The mask that a name alone calls for: of a table that isn't known, a temporary one, a function's result.</summary>
    internal ColumnMask? ByName(string column) => _engine.Find(Source, column, []);

    internal ColumnMask Whole(string column) => _engine.Unknown(column);

    /// <param name="schema">Null when the SQL gives none.</param>
    internal List<DbRelation> Relations(string? schema, string name) =>
        _relations[Fold(name)].Where(r => schema is null || Fold(r.Schema) == Fold(schema)).ToList();

    internal bool IsMasked(string relation) => _relations[Fold(relation)].Any(r => ColumnsOf(r).Any(c => c.Mask is not null));

    internal bool IsElsewhere(string name) => _elsewhere.Contains(Fold(name));

    internal IReadOnlyList<MaskedColumn> ColumnsOf(DbRelation relation)
    {
        if (_columns.TryGetValue(relation, out var known)) return known;
        // For a view that is behind itself. SQLite takes that definition, and fails when it is read.
        _columns[relation] = [.. relation.Columns.Select(c => new MaskedColumn(c.Name, Whole(c.Name), c.Hidden))];
        _working.Add(relation);
        try
        {
            return _columns[relation] = Work(relation);
        }
        finally
        {
            _working.RemoveAt(_working.Count - 1);
        }
    }

    /// <summary>A function or procedure that could show masked data: its text names some, or runs SQL that it puts together.</summary>
    internal bool IsMaskedRoutine(string name)
    {
        // Its text has its own name. That, or calling itself, adds nothing.
        var key = Fold(name);
        if (!HasMasks || (_working.Count > 0 && _working[^1] is DbRoutine self && Fold(self.Name) == key)) return false;
        foreach (var routine in _routines[key])
        {
            if (!_tainted.TryGetValue(routine, out var tainted))
            {
                // Two that call each other: not known yet, so it counts.
                if (_working.Contains(routine)) return true;
                _working.Add(routine);
                try
                {
                    tainted = _tainted[routine] = routine.Definition is null || Hides(routine.Definition);
                }
                finally
                {
                    _working.RemoveAt(_working.Count - 1);
                }
            }
            if (tainted) return true;
        }
        return false;
    }

    /// <summary>Whether SQL inside a string or a routine names something masked, or can't be read.</summary>
    internal bool Hides(string sql)
    {
        List<SqlToken> tokens;
        try
        {
            tokens = SqlReader.Names(SqlLexer.Tokenize(sql, Dialect), Dialect);
        }
        catch (ToolException)
        {
            return true;
        }
        return HidesTokens(tokens);
    }

    /// <summary>The same test over tokens already read, for a routine's body as it is being created (spike B8).</summary>
    internal bool HidesTokens(IReadOnlyList<SqlToken> tokens)
    {
        var list = tokens as List<SqlToken> ?? [.. tokens];
        return Unreadable(list) is not null || Touches(list)
            || (Dialect.IsPostgres && list.Any(t => t.Is("EXECUTE")))
            // PostgreSQL keeps a function's body in a string.
            || list.Any(t => t.Kind == SqlTokenKind.String && t.Text.StartsWith('$') && Hides(Unquote(t.Text)));
    }

    /// <summary>Case, accents and full-width letters count for nothing: with some collations SQL Server takes <c>ｅｍáｉｌ</c> for
    /// <c>email</c>. Two names that a server tells apart then share the mask of either.</summary>
    internal static string Fold(string name)
    {
        if (Ascii.IsValid(name)) return name.ToLowerInvariant();
        try
        {
            name = name.Normalize(NormalizationForm.FormKD);
        }
        catch (ArgumentException)
        {
            // A lone surrogate.
        }
        var text = new StringBuilder(name.Length);
        foreach (var c in name)
            if (CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.Format or UnicodeCategory.Control))
                // Some collations expand a letter to two, so paßport_number is the column passport_number. These are the common ones.
                text.Append(c switch
                {
                    'đ' or 'Đ' => "d", 'ø' or 'Ø' => "o", 'ł' or 'Ł' => "l", 'ı' => "i",
                    'ß' or 'ẞ' => "ss", 'æ' or 'Æ' => "ae", 'œ' or 'Œ' => "oe", 'þ' or 'Þ' => "th",
                    _ => char.ToLowerInvariant(c).ToString(),
                });
        return text.ToString();
    }

    /// <summary>The name that the server reads: SQL Server drops spaces at its end, and PostgreSQL what is past 63 bytes.</summary>
    internal static string Read(string name, SqlDialect dialect)
    {
        if (dialect.IsTSql) return name.TrimEnd(' ');
        if (!dialect.IsPostgres || Encoding.UTF8.GetByteCount(name) <= 63) return name;
        var length = 0;
        return string.Concat(name.EnumerateRunes().TakeWhile(r => (length += r.Utf8SequenceLength) <= 63));
    }

    internal static string Unquote(string text)
    {
        if (text.StartsWith('$')) return text[(text.IndexOf('$', 1) + 1)..text.LastIndexOf('$', text.Length - 2)];
        return text[(text.IndexOf('\'') + 1)..^1].Replace("''", "'", StringComparison.Ordinal);
    }

    private ColumnMask? Own(DbRelation relation, DbColumn column) =>
        _engine.Find(Source, column.Name, [new ColumnOrigin(relation.Schema, relation.Name, column.Name, Exact: !relation.IsTemporary)]);

    private List<MaskedColumn> Work(DbRelation relation)
    {
        var bases = relation.Bases.SelectMany(b => Relations(b.Schema, b.Name)).Select(ColumnsOf).ToList();
        if (relation.IsSynonym) return bases.Count > 0 ? [.. bases[0]] : [];
        var behind = relation.IsView ? Behind(relation) : null;
        var columns = relation.Columns.Select((c, i) =>
        {
            var mask = Own(relation, c);
            // Exclude is the owner's word that this very column is fine, whatever is behind it.
            if (mask is null && !_engine.IsExcluded(Source, new ColumnOrigin(relation.Schema, relation.Name, c.Name)))
                mask = behind?[i] ?? bases.SelectMany(b => b).FirstOrDefault(b => b.Mask is not null && Fold(b.Name) == Fold(c.Name))?.Mask
                    ?? (relation.IsShadow && bases.Any(b => b.Any(x => x.Mask is not null)) ? Whole(c.Name) : null);
            return new MaskedColumn(c.Name, mask, c.Hidden);
        }).ToList();
        // A full-text table's hidden column, of the table's own name, searches all the others.
        if (Dialect.IsSqlite && columns.Any(c => c.Mask is not null))
            for (var i = 0; i < columns.Count; i++)
                if (columns[i].Hidden) columns[i] = columns[i] with { Mask = columns[i].Mask ?? Whole(columns[i].Name) };
        // A computed column may use another one.
        for (var again = true; again;)
        {
            again = false;
            var masked = columns.Where(c => c.Mask is not null).Select(c => Fold(c.Name)).ToHashSet();
            for (var i = 0; i < columns.Count; i++)
            {
                if (columns[i].Mask is not null || relation.Columns[i].Computed is not { } computed || masked.Count == 0) continue;
                if (!Mentions(computed, masked)) continue;
                columns[i] = columns[i] with { Mask = Whole(columns[i].Name) };
                again = true;
            }
        }
        return columns;
    }

    private bool Mentions(string expression, HashSet<string> names)
    {
        try
        {
            return SqlLexer.Tokenize(expression, Dialect).Any(t => t.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName && (names.Contains(Fold(t.Text)) || IsMaskedRoutine(t.Text)));
        }
        catch (ToolException)
        {
            return true;
        }
    }

    /// <summary>The masks of a view's columns by what its SQL selects, an expression of masked columns included.</summary>
    private List<ColumnMask?>? Behind(DbRelation view)
    {
        if (!HasMasks) return null;
        var whole = view.Columns.Select(c => (ColumnMask?)Whole(c.Name)).ToList();
        if (view.Definition is null) return whole;
        try
        {
            var tokens = SqlReader.Body(SqlReader.Names(SqlLexer.Tokenize(view.Definition, Dialect), Dialect));
            if (Unreadable(tokens) is not null) return whole;
            if (!Touches(tokens)) return null;
            var shown = new SqlReader(this, tokens, lenient: true).View();
            return !shown.Open && shown.Columns.Count == view.Columns.Count ? [.. shown.Columns.Select(c => c.Mask)] : whole;
        }
        catch (ToolException)
        {
            return whole;
        }
    }

    private bool Touches(List<SqlToken> tokens) => tokens.Any(t => t.Kind switch
    {
        SqlTokenKind.Word or SqlTokenKind.QuotedName => IsNamed(t.Text),
        SqlTokenKind.String when Dialect.IsSqlite => IsNamed(Unquote(t.Text)),
        _ => false,
    });

    private bool IsNamed(string name)
    {
        var key = Fold(name);
        if (_named.TryGetValue(key, out var known)) return known;
        var masked = ByName(key) is not null || ByName(name) is not null || IsMasked(name) || IsMaskedRoutine(name);
        // While something is being worked out, a no may only mean "not yet".
        if (masked || _working.Count == 0) _named[key] = masked;
        return masked;
    }

    /// <summary>The first name that no check of columns could cover.</summary>
    private string? Unreadable(List<SqlToken> tokens)
    {
        // standard_conforming_strings = off makes the server read a string differently than the lexer, so a masked value slips past
        // (spike B3). The name can hide in a string: set_config('standard_conforming_strings', …), ALTER ROLE/DATABASE … SET ….
        if (HasMasks && Dialect.IsPostgres && tokens.Any(t =>
            (t.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName && Fold(t.Text) == "standard_conforming_strings")
            || (t.Kind == SqlTokenKind.String && Unquote(t.Text).Equals("standard_conforming_strings", StringComparison.OrdinalIgnoreCase))))
            return "standard_conforming_strings";
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind is not (SqlTokenKind.Word or SqlTokenKind.QuotedName)) continue;
            var name = Fold(token.Text);
            var next = i + 1 < tokens.Count ? tokens[i + 1] : default;
            if (HasMasks)
            {
                if (_blocked.Contains(name) || (Dialect.IsPostgres && name.StartsWith("dblink", StringComparison.Ordinal))) return token.Text;
                // An escaped name can spell any other.
                if (Dialect.IsPostgres && token.Is("U") && next.IsSymbol('&') && i + 2 < tokens.Count && tokens[i + 2].Kind is SqlTokenKind.QuotedName or SqlTokenKind.String) return "U&";
                if (Dialect.IsTSql && (token.Is("EXEC") || token.Is("EXECUTE")))
                {
                    // EXEC @rc = @p runs @p; the return-value assignment comes first, so look past it.
                    var at = next.Kind == SqlTokenKind.Word && next.Text[0] == '@' && i + 2 < tokens.Count && tokens[i + 2].IsSymbol('=') ? i + 3 : i + 1;
                    var arg = at < tokens.Count ? tokens[at] : default;
                    if (arg.IsSymbol('(') || (arg.Kind == SqlTokenKind.Word && arg.Text.Length > 0 && arg.Text[0] == '@' && !(at + 1 < tokens.Count && tokens[at + 1].IsSymbol('=')))) return $"{token.Text} of a string";
                }
                // These change what the result sets are, so the masks would line up with the wrong one.
                if (Dialect.IsTSql && token.Is("SET") && (next.Is("STATISTICS") || next.Is("SHOWPLAN_XML") || next.Is("SHOWPLAN_ALL") || next.Is("SHOWPLAN_TEXT") || next.Is("FMTONLY") || next.Is("NOEXEC"))) return $"SET {next.Text}";
                // Reads raw pages or other sessions, past the column checks.
                if (Dialect.IsTSql && token.Is("DBCC")) return next.Kind == SqlTokenKind.Word ? $"DBCC {next.Text}" : "DBCC";
                // USE switches the database, so what follows it is read against the wrong catalog.
                if (Dialect.IsTSql && token.Is("USE") && tokens.Skip(i + 2).Any(t => !t.IsSymbol(';'))) return "USE with more SQL in the batch";
                if (Dialect.IsPostgres && i == 0 && token.Is("DO") && tokens.Any(t => t.Kind == SqlTokenKind.String && Hides(Unquote(t.Text)))) return "DO";
            }
            if (HasMasks && _links.Contains(name)) return $"{token.Text} (a synonym for another database)";
            // server.database.schema.table or database.schema.table, where a part may be empty. A name that is also a schema of this
            // database (Sales.Customer.id) is one of its own, not another database's.
            if (HasMasks && next.IsSymbol('.') && !(i > 0 && tokens[i - 1].IsSymbol('.')) && _elsewhere.Contains(name) && !_schemas.Contains(name))
            {
                var dots = 0;
                var last = i;
                while (last + 1 < tokens.Count && (tokens[last + 1].IsSymbol('.') || (tokens[last].IsSymbol('.') && tokens[last + 1].Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName)))
                    if (tokens[++last].IsSymbol('.')) dots++;
                if (dots >= 2 && !tokens.Skip(i).Take(last - i).Any(t => Fold(t.Text) is "sys" or "information_schema")) return $"{token.Text}… (another database)";
            }
        }
        return null;
    }

    private static HashSet<string> Words(string list) => [.. list.Split(' ')];
}
