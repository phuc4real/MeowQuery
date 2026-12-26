using System.Globalization;
using MeowQuery.Core.Sql;

namespace MeowQuery.Core.Masking;

/// <summary>What one result set shows: a mask for each column, in order.</summary>
/// <param name="Open">The columns' number or order isn't known, as for <c>SELECT *</c> from a temporary table.</param>
internal sealed record MaskedResult(IReadOnlyList<MaskedColumn> Columns, bool Open)
{
    /// <summary>A statement that returns no rows.</summary>
    public static readonly MaskedResult None = new([], false);

    public bool Masked => Columns.Any(c => c.Mask is not null);
}

/// <summary>Follows the masked columns through a statement (FR-10.5). It reads only the shape of the SQL: which tables each SELECT
/// is from, and which names each clause uses. A masked column may be selected as it is, counted, or checked for NULL; anything else
/// is refused, and so is SQL whose shape it doesn't know. It never has to accept SQL just because the server might.</summary>
internal sealed class SqlReader
{
    private const int MaxDepth = 60;
    private const int MaxSteps = 2_000_000;

    /// <summary>What ends a list or a condition, outside brackets.</summary>
    private static readonly HashSet<string> Clauses = Words("FROM WHERE GROUP HAVING WINDOW ORDER LIMIT OFFSET FETCH FOR UNION INTERSECT EXCEPT INTO OPTION RETURNING");

    /// <summary>What starts a statement. T-SQL needs no ';' before it. All are reserved words there.</summary>
    private static readonly HashSet<string> Statements = Words(
        "SELECT INSERT UPDATE DELETE MERGE EXEC EXECUTE DECLARE SET IF WHILE BEGIN COMMIT ROLLBACK SAVE PRINT RAISERROR RETURN CREATE ALTER DROP TRUNCATE GRANT REVOKE DENY USE DBCC " +
        "OPEN CLOSE DEALLOCATE WAITFOR BACKUP RESTORE KILL GOTO BREAK CONTINUE REVERT CHECKPOINT");

    private static readonly HashSet<string> Joins = Words("JOIN INNER CROSS NATURAL ON USING");
    private static readonly HashSet<string> Sides = Words("LEFT RIGHT FULL OUTER");
    private static readonly HashSet<string> NoAlias = Words("SET VALUES DEFAULT OUTPUT WITH TABLESAMPLE PIVOT UNPIVOT APPLY INDEXED NOT WHEN AS STRAIGHT_JOIN MATCH_RECOGNIZE");

    /// <summary>After one of these a last word is part of the expression, not its alias.</summary>
    private static readonly HashSet<string> Operators = Words("NOT IS AND OR LIKE ILIKE IN COLLATE BETWEEN ESCAPE CASE WHEN THEN ELSE GLOB REGEXP MATCH ANY ALL SOME EXISTS DISTINCT FROM ZONE TO SIMILAR OVER");
    private static readonly HashSet<string> Values = Words("NULL END TRUE FALSE UNKNOWN ISNULL NOTNULL");

    private static readonly HashSet<string> BeforeNullTest = Words("AND OR NOT WHERE WHEN ON HAVING THEN ELSE SELECT CASE");
    private static readonly HashSet<string> Locks = Words("UPDATE SHARE NO KEY BROWSE READ");
    private static readonly HashSet<string> Hints = Words(
        "NOLOCK READUNCOMMITTED READCOMMITTED READPAST ROWLOCK PAGLOCK TABLOCK TABLOCKX UPDLOCK XLOCK HOLDLOCK SERIALIZABLE REPEATABLEREAD SNAPSHOT NOWAIT INDEX FORCESEEK FORCESCAN NOEXPAND");

    /// <summary>What an ORDER BY item may add to a position.</summary>
    private static readonly HashSet<string> Directions = Words("ASC DESC NULLS FIRST LAST");

    /// <summary>Words a position may follow: a grouping construct, or the start of its item.</summary>
    private static readonly HashSet<string> BeforePosition = Words("ROLLUP CUBE SETS DISTINCT ALL");

    /// <summary>Words a position may be followed by, besides the item's end: an ordering modifier.</summary>
    private static readonly HashSet<string> AfterPosition = Words("ASC DESC NULLS FIRST LAST COLLATE USING");
    private static readonly HashSet<string> SystemColumns = Words("CTID XMIN XMAX CMIN CMAX TABLEOID");
    private static readonly HashSet<string> Harmless = Words(
        "DROP TRUNCATE GRANT REVOKE DENY ANALYZE VACUUM REINDEX SHOW PRAGMA LOCK COMMIT ROLLBACK SAVE SAVEPOINT RELEASE START END ABORT RESET USE COMMENT CLUSTER REFRESH CHECKPOINT ATTACH DETACH");

    private readonly MaskedDatabase _db;
    private readonly List<SqlToken> _tokens;
    private readonly bool _lenient;
    private int _at;
    private int _depth;
    private int _steps;

    /// <summary>A masked column was used in what is being read. Only when lenient; otherwise that throws.</summary>
    private bool _hit;

    /// <param name="lenient">For a view's SQL, which the owner wrote: an expression of a masked column is a masked column, and
    /// conditions are the owner's business.</param>
    public SqlReader(MaskedDatabase db, List<SqlToken> tokens, bool lenient) => (_db, _tokens, _lenient) = (db, tokens, lenient);

    private SqlDialect Dialect => _db.Dialect;

    private SqlToken Now => Peek(0);

    private SqlToken Peek(int n) => _at + n < _tokens.Count ? _tokens[_at + n] : default;

    public static ToolException Violation(string message) => new(ErrorCodes.MaskingViolation, message + " Nothing was executed.");

    /// <summary>The tokens with the names as the server reads them. In SQLite they may stand in single quotes: 't'.'c' is a column.</summary>
    public static List<SqlToken> Names(IReadOnlyList<SqlToken> tokens, SqlDialect dialect)
    {
        var names = tokens.Select(t => t.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName ? t with { Text = MaskedDatabase.Read(t.Text, dialect) } : t).ToList();
        if (!dialect.IsSqlite) return names;
        for (var i = 0; i < names.Count; i++)
            if (names[i].Kind == SqlTokenKind.String && ((i > 0 && names[i - 1].IsSymbol('.')) || (i + 1 < names.Count && names[i + 1].IsSymbol('.'))))
                names[i] = names[i] with { Kind = SqlTokenKind.QuotedName, Text = MaskedDatabase.Unquote(names[i].Text) };
        return names;
    }

    /// <summary>What follows CREATE VIEW … AS. PostgreSQL gives a view's SELECT alone.</summary>
    public static List<SqlToken> Body(List<SqlToken> tokens)
    {
        if (tokens.Count == 0 || !tokens[0].Is("CREATE")) return tokens;
        var depth = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].IsSymbol('(')) depth++;
            else if (tokens[i].IsSymbol(')')) depth--;
            else if (depth == 0 && tokens[i].Is("AS")) return tokens[(i + 1)..];
        }
        return tokens;
    }

    public MaskedResult View()
    {
        var shown = Query(null);
        if (Take("WITH")) { Expect("CHECK"); Expect("OPTION"); }
        while (Now.IsSymbol(';')) _at++;
        if (_at < _tokens.Count) throw Lost();
        return shown;
    }

    /// <summary>The result sets of a statement, or of the several that a T-SQL one with DECLARE holds.</summary>
    public IReadOnlyList<MaskedResult> Script()
    {
        var results = new List<MaskedResult>();
        while (_at < _tokens.Count)
        {
            if (Now.IsSymbol(';')) { _at++; continue; }
            var from = _at;
            if (Statement() is { } result && result != MaskedResult.None) results.Add(result);
            // Only T-SQL has a next statement without a ';'.
            if (_at == from || (!Dialect.IsTSql && _at < _tokens.Count && !Now.IsSymbol(';'))) throw Lost();
        }
        return results;
    }

    // ---- Statements

    private MaskedResult? Statement()
    {
        if (Now.Is("EXPLAIN")) return Explain();
        if (StartsQuery(_at) || Now.IsSymbol('(')) return Query(null);
        if (Dialect.IsTSql && Now.Is("UPDATE") && Peek(1).Is("STATISTICS")) return Rest();
        if (IsDml(Now)) return Dml(new Scope(null));
        if (Dialect.IsTSql)
        {
            if (Now.Is("DECLARE")) return Declare();
            if (Now.Is("SET") || Now.Is("PRINT"))
            {
                _at++;
                Region(new Scope(null), "a variable");
                return null;
            }
            if (Now.Is("EXEC") || Now.Is("EXECUTE") || Now.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName && ReadOnlyCheck.IsAllowedProcedure(_tokens, _at))
            {
                if (!ReadOnlyCheck.IsAllowedProcedure(_tokens, Now.Is("EXEC") || Now.Is("EXECUTE") ? _at + 1 : _at)) throw Violation("The procedure or its arguments name masked data, and strict masking can't see what it returns.");
                _at = _tokens.Count;
                return null;
            }
            if (Now.Is("BEGIN") && (Peek(1).Is("TRAN") || Peek(1).Is("TRANSACTION"))) return Rest();
        }
        else if (Now.Is("BEGIN") || Now.Is("SET")) return Rest();
        if (Match(Now, Harmless) && !(Dialect.IsTSql && Now.Is("END"))) return Rest();
        if (Now.Is("CREATE")) return Create();
        if (Now.Is("ALTER")) return Alter();
        throw Lost();
    }

    /// <summary>A statement that shows no data. T-SQL may have another one right after it.</summary>
    private MaskedResult? Rest()
    {
        var grants = Now.Is("GRANT") || Now.Is("REVOKE") || Now.Is("DENY");
        _at++;
        for (; _at < _tokens.Count && !Now.IsSymbol(';'); _at++)
        {
            if (Now.Is("ON")) grants = false;
            if (!grants && Dialect.IsTSql && (Match(Now, Statements) || Now.Is("WITH") && Peek(1).Kind != SqlTokenKind.Symbol)) return null;
        }
        return null;
    }

    private MaskedResult? Explain()
    {
        _at++;
        if (Dialect.IsSqlite) { if (Take("QUERY")) Expect("PLAN"); }
        else if (Now.IsSymbol('(') && !StartsQuery(_at + 1)) SkipBrackets();
        else while (Now.Is("ANALYZE") || Now.Is("ANALYSE") || Now.Is("VERBOSE")) _at++;
        if (!StartsQuery(_at) && !Now.IsSymbol('(') && !IsDml(Now) && !Now.Is("CREATE")) throw Lost();
        Statement();
        // The plan itself, a column or several of text.
        return new MaskedResult([], Open: true);
    }

    private MaskedResult? Declare()
    {
        _at++;
        while (true)
        {
            if (Now.Kind != SqlTokenKind.Word || Now.Text[0] != '@') throw Lost();
            _at++;
            Take("AS");
            if (Take("TABLE")) SkipBrackets();
            else
            {
                Chain();
                if (Now.IsSymbol('(')) SkipBrackets();
                if (Now.IsSymbol('=')) Region(new Scope(null), "a variable", comma: true);
            }
            if (!Now.IsSymbol(',')) return null;
            _at++;
        }
    }

    private MaskedResult? Create()
    {
        var end = Math.Min(_at + 8, _tokens.Count);
        for (var i = _at + 1; i < end; i++)
        {
            var word = _tokens[i];
            if (word.Is("TRIGGER") || word.Is("RULE") || word.Is("POLICY")) throw Lost();
            if (word.Is("VIEW") || word.Is("FUNCTION") || word.Is("PROC") || word.Is("PROCEDURE"))
            {
                // What it shows is worked out from the database when it is used; a body that reads masked data is refused in Check (B8).
                _at = _tokens.Count;
                return null;
            }
            if (word.Is("INDEX"))
            {
                _at = i + 1;
                return Index();
            }
            if (word.Is("STATISTICS") || word.Is("SCHEMA") || word.Is("DATABASE")) return Rest();
            if (!word.Is("TABLE")) continue;
            var depth = 0;
            for (_at = i + 1; _at < _tokens.Count && !Now.IsSymbol(';'); _at++)
            {
                if (Now.IsSymbol('(')) depth++;
                else if (Now.IsSymbol(')')) depth--;
                else if (depth == 0 && Now.Is("AS") && (StartsQuery(_at + 1) || Peek(1).IsSymbol('(')))
                {
                    _at++;
                    if (Query(null).Masked) throw Copy();
                    if (Take("WITH")) { Take("NO"); Expect("DATA"); }
                    return null;
                }
                else if (Now.Is("SELECT")) throw Lost();
                // T-SQL needs no ';' before the next statement, so one may follow the table on the same line: it is read on its own.
                else if (Dialect.IsTSql && depth == 0 && (IsDml(Now) || Now.Is("MERGE") || Now.Is("EXEC") || Now.Is("EXECUTE"))) return null;
            }
            return null;
        }
        throw Lost();
    }

    /// <summary>Its columns alone show nothing. An expression or a condition can fail for some values, which tells about them.</summary>
    private MaskedResult? Index()
    {
        while (_at < _tokens.Count && !Now.Is("ON") && !Now.IsSymbol(';')) _at++;
        Expect("ON");
        Take("ONLY");
        var scope = new Scope(null);
        scope.Sources.Add(Named(Chain(), scope));
        if (Take("USING")) _at++;
        if (!Now.IsSymbol('(')) return Rest();
        var end = CloseOf(_at);
        _at++;
        while (_at < end)
        {
            var part = Math.Min(End(_at, comma: true), end);
            if (part == _at) throw Lost();
            var plain = _tokens[_at..part].All(t => t.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName || t.IsSymbol('.'));
            if (!plain) Scan(_at, part, scope, "an index expression");
            _at = part < end ? part + 1 : end;
        }
        _at = end + 1;
        while (_at < _tokens.Count && !Now.IsSymbol(';') && !Now.Is("WHERE") && !(Dialect.IsTSql && Match(Now, Statements)))
            if (Now.IsSymbol('(')) SkipBrackets(); else _at++;
        if (Take("WHERE")) Region(scope, "WHERE");
        if (Dialect.IsTSql && Take("WITH")) SkipBrackets();
        return null;
    }

    /// <summary>Adding and dropping shows nothing. A new name, or a type made from another column, would take a column's mask away.</summary>
    private MaskedResult? Alter()
    {
        if (Peek(1).Is("VIEW") || Peek(1).Is("FUNCTION") || Peek(1).Is("PROC") || Peek(1).Is("PROCEDURE"))
        {
            _at = _tokens.Count;
            return null;
        }
        if (!Peek(1).Is("TABLE")) throw Lost();
        _at += 2;
        while (Now.Is("IF") || Now.Is("EXISTS") || Now.Is("ONLY")) _at++;
        var scope = new Scope(null);
        scope.Sources.Add(Named(Chain(), scope));
        if (Dialect.IsTSql && Take("WITH")) _at++;
        if (!Now.Is("ADD") && !Now.Is("DROP")) throw Violation("Strict masking takes only ADD and DROP in an ALTER TABLE of a table with masked columns: other changes can take a mask away.");
        var depth = 0;
        for (; _at < _tokens.Count && !Now.IsSymbol(';'); _at++)
            if (Now.IsSymbol('(')) depth++;
            else if (Now.IsSymbol(')')) depth--;
            else if ((Now.Is("CHECK") || Now.Is("AS")) && Peek(1).IsSymbol('('))
            {
                // It is tried on every row, and may fail.
                var end = CloseOf(_at + 1);
                Scan(_at + 2, end, scope, Now.Is("CHECK") ? "a CHECK" : "a computed column");
                _at = end;
            }
            else if (Now.Is("RENAME") || Now.Is("USING") || Now.Is("SWITCH") || Now.Is("ATTACH") || Now.Is("INHERIT") || Now.Is("ALTER") || (Dialect.IsTSql && Now.Is("SELECT"))) throw Lost();
            // T-SQL needs no ';' before the next statement, so one may follow the table change: it is read on its own.
            else if (Dialect.IsTSql && depth == 0 && (IsDml(Now) || Now.Is("MERGE") || Now.Is("EXEC") || Now.Is("EXECUTE"))) return null;
        return null;
    }

    private static bool IsDml(SqlToken token) => token.Is("INSERT") || token.Is("UPDATE") || token.Is("DELETE") || token.Is("REPLACE");

    private MaskedResult Dml(Scope scope)
    {
        Enter();
        var kind = Now;
        _at++;
        if (Dialect.IsTSql && Now.Is("TOP")) Top(scope);
        if (Take("OR")) _at++;
        var insert = kind.Is("INSERT") || kind.Is("REPLACE");
        Take(insert ? "INTO" : "FROM");
        var only = Take("ONLY");
        var name = Chain();
        if (name.Count == 0) throw Lost();
        if (only || Now.IsSymbol('*')) { if (Now.IsSymbol('*')) _at++; }
        var known = name.Count == 1 && scope.Cte(name[0]) is not null || _db.Relations(name.Count > 1 ? name[^2] : null, name[^1]).Count > 0;
        // A CTE of the target's name shadows the table only on SQL Server; elsewhere UPDATE/DELETE writes the real table, so a CTE
        // called "people" must not hide that people's columns are masked.
        var target = known ? Named(name, Dialect.IsTSql ? scope : new Scope(null)) : new Source(name[^1], [], true);
        while (Dialect.IsTSql && Now.Is("WITH") && Peek(1).IsSymbol('(')) { _at++; SkipBrackets(); }
        if (Take("AS")) target = target with { Name = NextName() };
        else if (!insert && IsAlias(Now)) target = target with { Name = NextName() };
        if (known) scope.Sources.Add(target);
        int[]? shown = null;
        var into = false;
        if (insert)
        {
            if (Now.IsSymbol('(') && !StartsQuery(_at + 1)) SkipBrackets();
            if (Take("OVERRIDING")) { _at++; Expect("VALUE"); }
            Output();
            if (Take("DEFAULT")) Expect("VALUES");
            else if (Now.Is("EXEC") || Now.Is("EXECUTE")) throw Lost();
            else if (Query(new Scope(scope, onlyCtes: true)).Masked) throw Copy();
            while (Take("ON"))
            {
                Expect("CONFLICT");
                scope.Special.Add(new Source("excluded", [.. target.Columns.Select(c => c with { Mask = null })], target.Open));
                if (Take("ON")) { Expect("CONSTRAINT"); _at++; }
                else
                {
                    if (Now.IsSymbol('(')) SkipBrackets();
                    if (Take("WHERE")) Region(scope, "WHERE");
                }
                Expect("DO");
                if (Take("NOTHING")) continue;
                Expect("UPDATE");
                Expect("SET");
                Assign(scope);
                if (Take("WHERE")) Region(scope, "WHERE");
            }
        }
        else
        {
            var set = -1;
            if (kind.Is("UPDATE"))
            {
                Expect("SET");
                set = _at;
                _at = End(_at, comma: false);
            }
            Output();
            var joins = Take("FROM") || Take("USING") ? From(scope) : [];
            if (!known && scope.Sources.FirstOrDefault(s => Same(s.Name, name[^1])) is { } aliased) target = aliased;
            var after = _at;
            foreach (var (start, end) in joins) Scan(start, end, scope, "JOIN");
            if (set >= 0)
            {
                _at = set;
                Assign(scope);
            }
            _at = after;
            if (Take("WHERE")) Region(scope, "WHERE");
        }
        if (Take("RETURNING")) (shown, _at) = ([_at, End(_at, comma: false)], End(_at, comma: false));
        if (Now.Is("ORDER") || Now.Is("LIMIT") || Now.Is("OPTION")) Tail(scope, null);
        foreach (var special in new[] { "inserted", "deleted", "old", "new" }) scope.Special.Add(target with { Name = special });
        Leave();
        if (shown is null) return MaskedResult.None;
        var rest = _at;
        var result = Items(shown[0], shown[1], scope);
        _at = rest;
        if (into && result.Masked) throw Copy();
        if (into) return MaskedResult.None;
        // SQLite's RETURNING * leaves out what is in FROM.
        return scope.Sources.Count > 1 ? result with { Open = true } : result;

        void Output()
        {
            if (!Dialect.IsTSql || !Take("OUTPUT")) return;
            var start = _at;
            var end = End(_at, comma: false);
            var depth = 0;
            for (var i = start; i < end; i++)
            {
                if (_tokens[i].IsSymbol('(')) depth++;
                else if (_tokens[i].IsSymbol(')')) depth--;
                else if (depth == 0 && (_tokens[i].Is("VALUES") || _tokens[i].Is("DEFAULT"))) end = i;
            }
            (shown, _at) = ([start, end], end);
            if (!Take("INTO")) return;
            into = true;
            if (Now.Kind == SqlTokenKind.Word && Now.Text[0] == '@') _at++; else Chain();
            if (Now.IsSymbol('(') && !StartsQuery(_at + 1)) SkipBrackets();
            if (Now.Is("OUTPUT")) throw Lost();
        }
    }

    /// <summary>SET a = 1, (b, c) = (…): what is on the left is written, not read.</summary>
    private void Assign(Scope scope)
    {
        var end = End(_at, comma: false);
        while (_at < end)
        {
            var part = Math.Min(End(_at, comma: true), end);
            var depth = 0;
            for (var i = _at; i < part; i++)
            {
                if (_tokens[i].IsSymbol('(')) depth++;
                else if (_tokens[i].IsSymbol(')')) depth--;
                else if (depth == 0 && _tokens[i].IsSymbol('='))
                {
                    _at = i + 1;
                    break;
                }
            }
            Scan(_at, part, scope, "SET");
            _at = part;
            if (_at < end && Now.IsSymbol(',')) _at++;
        }
    }

    // ---- Queries

    private bool StartsQuery(int at)
    {
        var token = at < _tokens.Count ? _tokens[at] : default;
        return token.Is("SELECT") || token.Is("VALUES") || (token.Is("WITH") && !(at + 1 < _tokens.Count && _tokens[at + 1].IsSymbol('(')))
            || (Dialect.IsPostgres && token.Is("TABLE") && at + 1 < _tokens.Count && _tokens[at + 1].Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName);
    }

    /// <summary>[WITH …] SELECT … [UNION …] [ORDER BY …], or a write that returns rows. Ends at the ')' or the statement's end.</summary>
    private MaskedResult Query(Scope? outer)
    {
        Enter();
        var scope = new Scope(outer);
        if (Now.Is("WITH")) Ctes(scope);
        if (IsDml(Now))
        {
            var written = Dml(scope);
            Leave();
            return written;
        }
        var (result, inner) = Term(scope);
        while (Now.Is("UNION") || Now.Is("INTERSECT") || Now.Is("EXCEPT"))
        {
            var word = Now.Text.ToUpperInvariant();
            _at++;
            var all = Take("ALL") && word == "UNION";
            if (!all) Take("DISTINCT");
            var right = Term(scope).Result;
            result = Combine(result, right, all, word);
            inner = null;
        }
        if (Tail(inner ?? scope, result))
        {
            // FOR JSON and FOR XML put every column into one text.
            if (result.Masked) Refuse("FOR JSON and FOR XML would put the masked columns into one text, where they can't be masked.");
            result = new MaskedResult([new MaskedColumn("", _hit ? _db.Whole("") : null)], false);
        }
        Leave();
        return result;
    }

    private void Ctes(Scope scope)
    {
        _at++;
        var recursive = Take("RECURSIVE") || !Dialect.IsPostgres;
        // One may use another that comes after it (PostgreSQL with RECURSIVE, SQLite).
        for (var i = _at; i < _tokens.Count; i++)
        {
            scope.Later.Add(MaskedDatabase.Fold(NameText(_tokens[i])));
            while (i < _tokens.Count && !_tokens[i].Is("AS")) i = _tokens[i].IsSymbol('(') ? CloseOf(i) + 1 : i + 1;
            while (i < _tokens.Count && !_tokens[i].IsSymbol('(')) i++;
            if (i < _tokens.Count) i = CloseOf(i) + 1;
            if (i >= _tokens.Count || !_tokens[i].IsSymbol(',')) break;
        }
        do
        {
            var name = NextName();
            scope.Later.Remove(MaskedDatabase.Fold(name));
            var names = Now.IsSymbol('(') ? NameList() : null;
            Expect("AS");
            if (Take("NOT")) Expect("MATERIALIZED"); else Take("MATERIALIZED");
            if (!Now.IsSymbol('(')) throw Lost();
            var start = _at;
            var result = Body();
            // One that reads itself is read again with what was found, until nothing new is masked.
            for (var n = 0; scope.SelfRead && result.Masked; n++)
            {
                if (n == 5) throw Lost();
                var before = result.Columns.Count(c => c.Mask is not null);
                scope.Ctes[MaskedDatabase.Fold(name)] = Renamed(result, names);
                _at = start;
                result = Body();
                if (result.Columns.Count(c => c.Mask is not null) == before) break;
            }
            scope.Self = null;
            scope.SelfRead = false;
            scope.Ctes[MaskedDatabase.Fold(name)] = Renamed(result, names);
            if (Now.Is("SEARCH") || Now.Is("CYCLE")) throw Lost();

            MaskedResult Body()
            {
                scope.Self = recursive ? MaskedDatabase.Fold(name) : null;
                _at++;
                var body = Query(scope);
                Close();
                return body;
            }
        }
        while (TakeSymbol(','));
    }

    /// <summary>One SELECT, VALUES, TABLE t, or a query in brackets.</summary>
    /// <returns>The scope is the SELECT's own, which its ORDER BY may use.</returns>
    private (MaskedResult Result, Scope? Inner) Term(Scope scope)
    {
        if (Now.IsSymbol('('))
        {
            _at++;
            var inside = Query(scope);
            Close();
            return (inside, null);
        }
        if (Take("VALUES"))
        {
            var width = 0;
            var masked = new List<bool>();
            do
            {
                if (!Now.IsSymbol('(')) throw Lost();
                var end = CloseOf(_at);
                _at++;
                for (width = 0; _at < end; width++)
                {
                    var part = Math.Min(End(_at, comma: true), end);
                    if (part == _at) throw Lost();
                    if (masked.Count == width) masked.Add(false);
                    masked[width] |= Scan(_at, part, scope, "VALUES");
                    _at = part;
                    if (_at < end) _at++;
                }
                _at = end + 1;
            }
            while (TakeSymbol(','));
            return (new MaskedResult([.. masked.Select((m, i) => new MaskedColumn($"column{i + 1}", m ? _db.Whole("") : null))], false), null);
        }
        if (Dialect.IsPostgres && Take("TABLE"))
        {
            Take("ONLY");
            var table = Named(Chain(), scope);
            if (Now.IsSymbol('*')) _at++;
            return (new MaskedResult([.. table.Columns.Where(c => !c.Hidden)], table.Open), null);
        }
        if (!Take("SELECT")) throw Lost();
        return Select(new Scope(scope));
    }

    private (MaskedResult Result, Scope Inner) Select(Scope scope)
    {
        var distinct = false;
        var on = -1;
        if (!Take("ALL") && Take("DISTINCT"))
        {
            distinct = !(Dialect.IsPostgres && Now.Is("ON"));
            if (!distinct)
            {
                on = ++_at;
                SkipBrackets();
            }
        }
        if (Dialect.IsTSql && Now.Is("TOP")) Top(scope);
        var (items, itemsEnd) = (_at, End(_at, comma: false));
        _at = itemsEnd;
        var into = false;
        if (Take("INTO"))
        {
            into = true;
            while (Now.Is("TEMP") || Now.Is("TEMPORARY") || Now.Is("UNLOGGED") || Now.Is("TABLE")) _at++;
            Chain();
        }
        var joins = Take("FROM") ? From(scope) : [];
        var after = _at;
        var result = Items(items, itemsEnd, scope);
        if (into && result.Masked) throw Copy();
        if (into) result = MaskedResult.None;
        if (distinct && result.Masked) Refuse("DISTINCT compares the values of its columns, so it can't be used with a masked one. Leave it out, or use GROUP BY with other columns.");
        if (on >= 0)
        {
            var close = CloseOf(on);
            Scan(on + 1, close, scope, "DISTINCT ON");
            if (result.Masked) Positions(result, on + 1, close, "DISTINCT ON");
        }
        // SQLite knows the aliases of the list in every clause, ON too.
        var named = new Scope(scope) { Outputs = result };
        foreach (var (start, end) in joins) Scan(start, end, Dialect.IsSqlite ? named : scope, "JOIN");
        _at = after;
        if (Take("WHERE")) Region(Dialect.IsSqlite ? named : scope, "WHERE");
        if (Take("GROUP"))
        {
            Expect("BY");
            Ordinals(result, "GROUP BY");
            Region(named, "GROUP BY");
        }
        if (Take("HAVING")) Region(named, "HAVING");
        if (Take("WINDOW")) Region(named, "WINDOW");
        return (result, named);
    }

    private void Top(Scope scope)
    {
        _at++;
        if (Now.IsSymbol('('))
        {
            var end = CloseOf(_at);
            Scan(_at + 1, end, scope, "TOP");
            _at = end + 1;
        }
        else _at++;
        Take("PERCENT");
        if (Now.Is("WITH") && Peek(1).Is("TIES")) _at += 2;
    }

    /// <summary>ORDER BY, LIMIT and what else may end a query.</summary>
    /// <returns>Whether the result is one text (FOR JSON, FOR XML).</returns>
    private bool Tail(Scope scope, MaskedResult? result)
    {
        var one = false;
        if (scope.Outputs is null && result is not null) scope = new Scope(scope) { Outputs = result };
        while (true)
        {
            if (Take("ORDER"))
            {
                Expect("BY");
                if (result is not null) Ordinals(result, "ORDER BY");
                Region(scope, "ORDER BY");
            }
            else if (Take("LIMIT") || Take("OFFSET") || Take("FETCH")) Region(scope, "LIMIT");
            else if (Take("OPTION")) SkipBrackets();
            else if (Take("FOR"))
            {
                one |= Now.Is("JSON") || Now.Is("XML");
                // FOR UPDATE OF t: no column, and UPDATE starts no statement here.
                if (!one && !Match(Now, Locks)) throw Lost();
                _at++;
                if (Now.Is("KEY") || Now.Is("UPDATE") || Now.Is("SHARE")) _at++;
                if (Now.Is("SHARE")) _at++;
                _at = End(_at, comma: false);
            }
            else return one;
        }
    }

    /// <summary>A position: ORDER BY 2, GROUP BY ROLLUP(1), DISTINCT ON (2). It is a use of that output column, as if it were named.
    /// A number inside a function's arguments, or part of a larger expression, is not one.</summary>
    private void Ordinals(MaskedResult result, string where)
    {
        if (!result.Masked) return;
        var end = End(_at, comma: false);
        Positions(result, _at, end, where);
    }

    private void Positions(MaskedResult result, int from, int to, string where)
    {
        // A '(' after a name opens a function call, whose arguments are not positions; any other opens a group whose numbers are.
        var inFunction = new Stack<bool>();
        for (var i = from; i < to; i++)
        {
            var token = _tokens[i];
            if (token.IsSymbol('('))
            {
                var call = i > from && _tokens[i - 1].Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName && !Match(_tokens[i - 1], BeforePosition);
                inFunction.Push(call || (inFunction.Count > 0 && inFunction.Peek()));
            }
            else if (token.IsSymbol(')'))
            {
                if (inFunction.Count > 0) inFunction.Pop();
            }
            else if (token.Kind == SqlTokenKind.Number && !(inFunction.Count > 0 && inFunction.Peek())
                && Structural(Before(from, i), BeforePosition, '(')
                && Structural(i + 1 < to ? _tokens[i + 1] : default, AfterPosition, ')'))
            {
                if (result.Open || !int.TryParse(token.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1 || n > result.Columns.Count)
                    Refuse($"{where} by a position isn't followed here. Name the column.");
                else if (result.Columns[n - 1].Mask is not null) Used(result.Columns[n - 1].Name, where);
            }
        }
    }

    /// <summary>The token before a position, seeing past a leading unary '+' that SQLite still reads as a position (ORDER BY +2).</summary>
    private SqlToken Before(int from, int i)
    {
        if (i <= from) return default;
        var prev = _tokens[i - 1];
        if (Dialect.IsSqlite && prev.IsSymbol('+')) return i - 1 > from ? _tokens[i - 2] : default;
        return prev;
    }

    /// <summary>A token that frames a position: the item's edge, a comma, the matching bracket, or a grouping or ordering word.</summary>
    private static bool Structural(SqlToken token, HashSet<string> words, char bracket) =>
        token.Kind == SqlTokenKind.None || token.IsSymbol(',') || token.IsSymbol(bracket) || Match(token, words);

    private MaskedResult Combine(MaskedResult left, MaskedResult right, bool all, string word)
    {
        if (!left.Masked && !right.Masked) return left with { Open = left.Open || right.Open };
        if (!all) Refuse($"{word} compares the rows, so it can't be used with a masked column. UNION ALL can.");
        if (left.Open || right.Open || left.Columns.Count != right.Columns.Count) throw Violation("Name the columns in each part of the UNION ALL instead of *: strict masking can't tell which of them are masked.");
        return new MaskedResult([.. left.Columns.Zip(right.Columns, (l, r) => l with
        {
            // Two kinds of values under one mask: the last digits of a phone are fine, those of an ID aren't.
            Mask = l.Mask is null || r.Mask is null ? l.Mask ?? r.Mask : l.Mask with { Column = "" } == r.Mask with { Column = "" } ? l.Mask : _db.Whole(l.Mask.Column),
        })], false);
    }

    // ---- FROM

    /// <returns>The join conditions, to be looked at when every table is known.</returns>
    private List<(int Start, int End)> From(Scope scope)
    {
        var conditions = new List<(int Start, int End)>();
        do Joined(scope, conditions); while (TakeSymbol(','));
        return conditions;
    }

    private void Joined(Scope scope, List<(int Start, int End)> conditions)
    {
        Table(scope, conditions);
        while (true)
        {
            var natural = Take("NATURAL");
            var start = _at;
            while (Now.Is("INNER") || Now.Is("CROSS") || Now.Is("OUTER") || Now.Is("LEFT") || Now.Is("RIGHT") || Now.Is("FULL")
                || Dialect.IsTSql && (Now.Is("LOOP") || Now.Is("HASH") || Now.Is("MERGE") || Now.Is("REMOTE"))) _at++;
            if (!Take("JOIN") && !(Dialect.IsTSql && _at > start && Take("APPLY")))
            {
                if (_at > start || natural) throw Lost();
                return;
            }
            Table(scope, conditions);
            if (natural)
            {
                scope.Shuffled = true;
                if (scope.Masked) Refuse("NATURAL JOIN compares columns by their names, so masked ones too. Write JOIN … ON.");
            }
            // a JOIN b JOIN c ON … ON …
            while ((Now.Is("ON") && !Peek(1).Is("CONFLICT")) || Now.Is("USING"))
            {
                if (Take("ON"))
                {
                    var end = End(_at, comma: true, joins: true);
                    conditions.Add((_at, end));
                    _at = end;
                    continue;
                }
                _at++;
                foreach (var name in NameList())
                    if (Find([name], scope) is not null) Used(name, "JOIN");
                scope.Shuffled = true;
                if (Now.Is("AS") && scope.Masked) throw Lost();
                if (Take("AS")) NextName();
            }
        }
    }

    private void Table(Scope scope, List<(int Start, int End)> conditions)
    {
        Take("LATERAL");
        Take("ONLY");
        Source source;
        if (Now.IsSymbol('('))
        {
            var inside = _at;
            while (inside < _tokens.Count && _tokens[inside].IsSymbol('(')) inside++;
            _at++;
            if (StartsQuery(inside) || IsDml(_tokens[Math.Min(inside, _tokens.Count - 1)]))
            {
                var result = Query(scope);
                Close();
                source = new Source(null, result.Columns, result.Open);
            }
            else
            {
                Enter();
                Joined(scope, conditions);
                Close();
                Leave();
                if ((Now.Is("AS") || IsAlias(Now)) && scope.Masked) throw Lost();
                if (Take("AS") || IsAlias(Now)) NextName();
                return;
            }
        }
        else
        {
            var start = _at;
            var name = Dialect.IsSqlite && Now.Kind == SqlTokenKind.String ? [MaskedDatabase.Unquote(_tokens[_at++].Text)] : Chain();
            if (name.Count == 0) throw Lost();
            if (Now.IsSymbol('(') && !IsHint(name, scope))
            {
                var end = CloseOf(_at);
                // found('x') searches a full-text table of SQLite.
                if (_db.IsMasked(name[^1])) Refuse($"'{Short(name[^1])}' has masked columns, so it can't be used as a function.");
                Call(name, start, scope);
                Scan(_at + 1, end, scope, "a function");
                _at = end + 1;
                source = new Source(name[^1], [], Open: true);
                if (Take("WITH"))
                {
                    if (Take("ORDINALITY")) { }
                    else if (Now.IsSymbol('(')) SkipBrackets();
                    else throw Lost();
                }
            }
            else source = Named(name, scope);
        }
        Extras();
        // AS (a int, b text), after a PostgreSQL function that returns records.
        if (Take("AS")) source = Now.IsSymbol('(') ? source : source with { Name = NextName() };
        else if (IsAlias(Now)) source = source with { Name = NextName() };
        if (Now.IsSymbol('('))
        {
            if (IsHintList()) SkipBrackets();
            else source = source with { Columns = Renamed(new MaskedResult(source.Columns, source.Open), NameList()).Columns };
        }
        Extras();
        if (Now.Is("PIVOT") || Now.Is("UNPIVOT") || Now.Is("MATCH_RECOGNIZE")) throw Lost();
        scope.Sources.Add(source);

        void Extras()
        {
            while (true)
            {
                if (Now.IsSymbol('*')) _at++;
                else if (Now.Is("WITH") && Peek(1).IsSymbol('(')) { _at++; SkipBrackets(); }
                else if (Dialect.IsSqlite && Take("INDEXED")) { Expect("BY"); NextName(); }
                else if (Dialect.IsSqlite && Now.Is("NOT") && Peek(1).Is("INDEXED")) _at += 2;
                else if (Take("TABLESAMPLE"))
                {
                    if (!Now.IsSymbol('(')) Chain();
                    SkipBrackets();
                    if (Take("REPEATABLE")) SkipBrackets();
                }
                else if (Dialect.IsTSql && Now.Is("FOR") && Peek(1).Is("SYSTEM_TIME"))
                {
                    _at += 2;
                    if (Take("ALL")) continue;
                    if (Take("CONTAINED")) { Expect("IN"); SkipBrackets(); continue; }
                    if (Take("AS")) { Expect("OF"); _at++; continue; }
                    if (!Take("FROM") && !Take("BETWEEN")) throw Lost();
                    _at++;
                    if (!Take("TO") && !Take("AND")) throw Lost();
                    _at++;
                }
                else return;
            }
        }
    }

    /// <summary>FROM t (NOLOCK), which could also be a function.</summary>
    private bool IsHint(List<string> name, Scope scope) =>
        Dialect.IsTSql && IsHintList() && (name.Count == 1 && scope.Cte(name[0]) is not null || _db.Relations(null, name[^1]).Count > 0);

    private bool IsHintList() => Dialect.IsTSql && Now.IsSymbol('(')
        && Match(Peek(1), Hints);

    private Source Named(List<string> name, Scope scope)
    {
        if (name.Count == 0) throw Lost();
        if (name.Count == 1 && scope.Cte(name[0]) is { } cte) return new Source(name[0], cte.Columns, cte.Open);
        var self = name.Count == 1 && scope.IsSelf(name[0]);
        var found = _db.Relations(name.Count > 1 && name[^2].Length > 0 ? name[^2] : null, name[^1]);
        if (found.Count == 0) return new Source(name[^1], [], Open: true);
        // Which one is meant is the server's to say, so each counts.
        return new Source(name[^1], [.. found.SelectMany(_db.ColumnsOf)], Open: self || found.Count > 1);
    }

    private static MaskedResult Renamed(MaskedResult result, List<string>? names)
    {
        if (names is null) return result;
        var columns = result.Columns.Where(c => !c.Hidden).ToList();
        if (result.Open && result.Masked) throw Violation("Name the columns instead of *: strict masking can't tell which of them the new names are for.");
        return result with { Columns = [.. columns.Select((c, i) => i < names.Count ? c with { Name = names[i] } : c), .. names.Skip(columns.Count).Select(n => new MaskedColumn(n, null))] };
    }

    // ---- What is selected

    private MaskedResult Items(int start, int end, Scope scope)
    {
        var columns = new List<MaskedColumn>();
        var open = false;
        var assigns = false;
        for (var i = start; i < end;)
        {
            var part = Math.Min(End(i, comma: true), end);
            if (part == i) throw Lost();
            Item(i, part);
            i = part + 1;
        }
        return assigns ? MaskedResult.None : new MaskedResult(columns, open);

        void Item(int from, int to)
        {
            if (_tokens[to - 1].IsSymbol('*') && (to - from == 1 || _tokens[to - 2].IsSymbol('.')))
            {
                _at = from;
                var of = to - from == 1 ? null : Chain();
                if (_at != to - 1 && !(of is not null && _at == to)) throw Lost();
                var sources = of is null ? scope.Sources : scope.Named(of[^1]);
                if (of is not null && sources.Count == 0 && scope.AnyMasked) throw Lost();
                foreach (var source in sources) columns.AddRange(source.Columns.Where(c => !c.Hidden));
                open |= sources.Count == 0 || sources.Any(s => s.Open) || (of is null && scope.Shuffled);
                return;
            }
            string? alias = null;
            if (Dialect.IsTSql && to - from > 2 && _tokens[from].Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName or SqlTokenKind.String)
            {
                var variable = _tokens[from].Kind == SqlTokenKind.Word && _tokens[from].Text[0] == '@';
                var equals = _tokens[from + 1].IsSymbol('=') ? from + 1 : variable && _tokens[from + 2].IsSymbol('=') ? from + 2 : -1;
                if (variable && equals > 0)
                {
                    // A variable could be used in any way afterwards.
                    assigns = true;
                    Scan(equals + 1, to, scope, "a variable");
                    return;
                }
                if (equals > 0)
                {
                    alias = NameText(_tokens[from]);
                    from = equals + 1;
                }
            }
            if (alias is null && to - from > 2 && _tokens[to - 2].Is("AS"))
            {
                alias = NameText(_tokens[to - 1]);
                to -= 2;
            }
            else if (alias is null && to - from > 1 && IsImplicitAlias(_tokens[to - 2], _tokens[to - 1]) && !ClosesOperator(to - 2)) alias = NameText(_tokens[--to]);
            _at = from;
            var name = Chain();
            if (name.Count > 0 && _at == to) columns.Add(new MaskedColumn(alias ?? name[^1], Find(name, scope)));
            else columns.Add(new MaskedColumn(alias ?? "", Scan(from, to, scope, "an expression") ? _db.Whole(alias ?? "") : null));
        }
    }

    /// <summary>PostgreSQL's <c>a OPERATOR(schema.op) b</c>: the <c>)</c> closes the operator's name, so <c>b</c> is an operand, not an
    /// alias. Taken for an alias, the operand's masked column would be read as if it weren't there.</summary>
    private bool ClosesOperator(int close)
    {
        if (!Dialect.IsPostgres || !_tokens[close].IsSymbol(')')) return false;
        var depth = 0;
        for (var i = close; i >= 0; i--)
            if (_tokens[i].IsSymbol(')')) depth++;
            else if (_tokens[i].IsSymbol('(') && --depth == 0) return i > 0 && _tokens[i - 1].Is("OPERATOR");
        return false;
    }

    private bool IsImplicitAlias(SqlToken before, SqlToken last)
    {
        if (last.Kind == SqlTokenKind.String ? Dialect.IsPostgres : last.Kind is not (SqlTokenKind.Word or SqlTokenKind.QuotedName)) return false;
        if (last.Kind == SqlTokenKind.Word && (last.Text[0] == '@' || Match(last, Values))) return false;
        return before.Kind switch
        {
            SqlTokenKind.Symbol => before.IsSymbol(')') || before.IsSymbol(']'),
            SqlTokenKind.Word => !Match(before, Operators),
            _ => true,
        };
    }

    private static string NameText(SqlToken token) => token.Kind == SqlTokenKind.String ? MaskedDatabase.Unquote(token.Text) : token.Text;

    // ---- Expressions

    private void Region(Scope scope, string where, bool comma = false)
    {
        var end = End(_at, comma);
        Scan(_at, end, scope, where);
        _at = end;
    }

    /// <summary>Looks at every name of an expression. Leaves the position at its end.</summary>
    /// <returns>Whether it uses a masked column. Only when lenient: otherwise that throws.</returns>
    private bool Scan(int from, int to, Scope scope, string where)
    {
        var before = _hit;
        _hit = false;
        for (_at = from; _at < to;)
        {
            Step();
            var token = Now;
            var previous = _at > from ? _tokens[_at - 1] : default;
            if (token.IsSymbol('('))
            {
                _at++;
                if (!StartsQuery(_at)) continue;
                var result = Query(scope);
                Close();
                // Whether there are rows says nothing about the columns.
                if (result.Masked && !previous.Is("EXISTS")) Refuse("A subquery that selects a masked column can't be part of an expression or a condition. Put it in FROM, or select the column directly.");
                continue;
            }
            if (token.IsSymbol('*') && (previous.IsSymbol('(') || previous.IsSymbol(',')))
            {
                var counted = previous.IsSymbol('(') && Peek(1).IsSymbol(')') && _at - 2 >= from && IsCount(_tokens[_at - 2]);
                if (!counted && scope.AnyMasked) Refuse("A function of * takes in every column, the masked ones too. Name the columns.");
                _at++;
                continue;
            }
            if (token.Kind is not (SqlTokenKind.Word or SqlTokenKind.QuotedName) || (token.Kind == SqlTokenKind.Word && token.Text[0] == '@'))
            {
                _at++;
                continue;
            }
            var start = _at;
            var name = Chain();
            if (previous.Is("AS") || previous.Is("COLLATE") || (previous.IsSymbol(':') && start - 2 >= from && _tokens[start - 2].IsSymbol(':')))
            {
                // A type's name, or a collation's.
                continue;
            }
            if (Now.IsSymbol('*') && _tokens[_at - 1].IsSymbol('.'))
            {
                if (scope.Named(name[^1]) is var rows && (rows.Count == 0 ? scope.AnyMasked : rows.Any(s => s.Masked))) Refuse($"'{name[^1]}.*' in an expression takes in every column, the masked ones too. Name the columns.");
                _at++;
                continue;
            }
            if (Now.IsSymbol('('))
            {
                if (name.Count == 1 && IsCount(_tokens[start]) && Counted(scope)) continue;
                Call(name, start, scope);
                continue;
            }
            // SQLite's "x IN t" tests x against a whole table or CTE, so a masked column in it is compared.
            if (Dialect.IsSqlite && previous.Is("IN") && (_db.IsMasked(name[^1]) || (name.Count == 1 && scope.Cte(name[0]) is { Masked: true })))
            {
                Used(name[^1], where);
                continue;
            }
            if (Find(name, scope) is null) continue;
            if ((start == from || previous.IsSymbol('(') || previous.IsSymbol(',') || Match(previous, BeforeNullTest)) && NullTest()) continue;
            Used(name[^1], where);
        }
        var hit = _hit;
        _hit = before;
        return hit;
    }

    private static bool IsCount(SqlToken token) => token.Is("COUNT") || token.Is("COUNT_BIG");

    /// <summary>COUNT(col), at its '('. COUNT(DISTINCT col) compares the values.</summary>
    private bool Counted(Scope scope)
    {
        var start = _at++;
        Take("ALL");
        if (Now.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName && !Now.Is("DISTINCT"))
        {
            var name = Chain();
            if (name.Count > 0 && Now.IsSymbol(')'))
            {
                Find(name, scope);
                _at++;
                return true;
            }
        }
        _at = start;
        return false;
    }

    /// <summary>IS [NOT] NULL and its short forms, and moves past it.</summary>
    private bool NullTest()
    {
        var length = Now.Is("IS") ? (Peek(1).Is("NULL") ? 2 : Peek(1).Is("NOT") && Peek(2).Is("NULL") ? 3 : 0)
            : !Dialect.IsTSql && (Now.Is("ISNULL") || Now.Is("NOTNULL")) ? 1
            : Dialect.IsSqlite && Now.Is("NOT") && Peek(1).Is("NULL") ? 2 : 0;
        _at += length;
        return length > 0;
    }

    /// <summary>A function's name, or a method of an xml column: people.doc.value(…).</summary>
    private void Call(List<string> name, int start, Scope scope)
    {
        if (_db.IsMaskedRoutine(name[^1])) Refuse($"The function '{name[^1]}' uses masked data, or runs SQL that it puts together, so strict masking can't tell what it returns.");
        for (var i = 1; i < name.Count; i++)
            if (Find(name[..i], scope) is not null) Used(name[i - 1], _tokens[start].Text);
    }

    // ---- Names

    /// <summary>The mask of the column that a name stands for: the nearest scope that has it decides, as on the server. A name
    /// that isn't found goes by itself.</summary>
    private ColumnMask? Find(List<string> name, Scope from)
    {
        var column = name[^1];
        if (name.Count > 6) throw Lost();
        // doc.x and people.doc.x: a part of a masked column.
        if (name.Count > 1 && !from.Knows(name[0]) && Find([name[0]], from) is { } whole) return whole with { Strategy = Configuration.MaskingStrategy.Full };
        for (var i = 1; i < name.Count - 1; i++)
            if (Find(name[..(i + 1)], from) is { } part) return part;
        var qualifier = name.Count > 1 ? name[^2] : null;
        var open = false;
        for (var scope = from; scope is not null; scope = scope.Parent)
        {
            if (qualifier is null && scope.Outputs?.Columns.FirstOrDefault(c => c.Mask is not null && Same(c.Name, column)) is { } output) return output.Mask;
            var sources = scope.Sources.Concat(scope.Special).Where(s => qualifier is null || Same(s.Name, qualifier)).ToList();
            var found = sources.SelectMany(s => s.Columns).Where(c => Same(c.Name, column)).ToList();
            if (found.Count > 0) return found.FirstOrDefault(c => c.Mask is not null)?.Mask ?? (open ? _db.ByName(column) : null);
            open |= sources.Any(s => s.Open);
            if (qualifier is null)
            {
                // PostgreSQL takes a table's name for its whole row.
                if (scope.Sources.Concat(scope.Special).Any(s => Same(s.Name, column) && s.Masked)) return _db.Whole(column);
            }
            else if (sources.Count > 0)
            {
                // PostgreSQL takes people.f for f(people): on a masked row the result is masked; on a clean row a masked routine
                // still reads masked data elsewhere, so it can't be followed, like a direct call.
                if (Dialect.IsPostgres && !SystemColumns.Contains(column.ToUpperInvariant()))
                {
                    if (sources.Any(s => s.Masked)) return _db.Whole(column);
                    if (_db.IsMaskedRoutine(column)) Refuse($"The function '{column}' uses masked data, or runs SQL that it puts together, so strict masking can't tell what it returns.");
                }
                break;
            }
        }
        if (_db.ByName(column) is { } mask) return mask;
        // CONTAINSTABLE(people, …): the table itself.
        return qualifier is null && _db.IsMasked(column) && !from.Knows(column) ? _db.Whole(column) : null;
    }

    private static bool Same(string? a, string b) => a is not null && MaskedDatabase.Fold(a) == MaskedDatabase.Fold(b);

    /// <summary>a.b.c, past the dots. Empty when there is no name here.</summary>
    private List<string> Chain()
    {
        var parts = new List<string>();
        while (Now.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName)
        {
            parts.Add(Now.Text);
            _at++;
            if (!Now.IsSymbol('.')) break;
            // database..table
            while (Now.IsSymbol('.'))
            {
                _at++;
                if (Now.IsSymbol('.')) parts.Add("");
            }
        }
        return parts;
    }

    private string NextName()
    {
        if (Now.Kind is not (SqlTokenKind.Word or SqlTokenKind.QuotedName or SqlTokenKind.String)) throw Lost();
        return NameText(_tokens[_at++]);
    }

    /// <summary>(a, b), or (a int, b text) after a function.</summary>
    private List<string> NameList()
    {
        var end = CloseOf(_at);
        var names = new List<string>();
        _at++;
        while (_at < end)
        {
            var part = Math.Min(End(_at, comma: true), end);
            names.Add(NextName());
            _at = part < end ? part + 1 : end;
        }
        _at = end + 1;
        return names;
    }

    private bool IsAlias(SqlToken token) => token.Kind switch
    {
        SqlTokenKind.QuotedName => true,
        SqlTokenKind.String => Dialect.IsSqlite,
        SqlTokenKind.Word => token.Text[0] != '@' && !Match(token, Clauses) && !Match(token, Joins) && !Match(token, Sides) && !Match(token, NoAlias) && !(Dialect.IsTSql && Match(token, Statements)),
        _ => false,
    };

    // ---- Moving about

    /// <summary>Where the current list, or its current part, ends: at a word that starts the next clause, a ')' that closes more
    /// than was opened, a ';'.</summary>
    private int End(int at, bool comma, bool joins = false)
    {
        var depth = 0;
        for (var i = at; i < _tokens.Count; i++)
        {
            Step();
            var token = _tokens[i];
            if (token.IsSymbol('(') || token.IsSymbol('[')) depth++;
            else if (token.IsSymbol(')') || token.IsSymbol(']'))
            {
                if (depth-- == 0) return i;
            }
            else if (depth > 0) continue;
            else if (token.IsSymbol(';') || (comma && token.IsSymbol(','))) return i;
            else if (token.Kind == SqlTokenKind.Word)
            {
                var previous = i > at ? _tokens[i - 1] : default;
                // A name, whatever it looks like: t.from, and in PostgreSQL 1 AS from.
                if (previous.IsSymbol('.') || (previous.Is("AS") && !Dialect.IsTSql)) continue;
                if (token.Is("FROM") && previous.Is("DISTINCT") && i - 2 >= at && (_tokens[i - 2].Is("IS") || _tokens[i - 2].Is("NOT"))) continue;
                if (token.Is("GROUP") && previous.Is("WITHIN")) continue;
                if (Match(token, Clauses)) return i;
                if (joins && (Match(token, Joins) || (Match(token, Sides) && !(i + 1 < _tokens.Count && _tokens[i + 1].IsSymbol('('))))) return i;
                if (Dialect.IsTSql && (Match(token, Statements) || token.Is("OUTPUT"))) return i;
                if (token.Is("WITH") && i + 1 < _tokens.Count && (_tokens[i + 1].Is("CHECK") || _tokens[i + 1].Is("NO") || _tokens[i + 1].Is("DATA"))) return i;
                // ON CONFLICT … SET a = 1 ON CONFLICT …
                if (token.Is("ON") && i + 1 < _tokens.Count && _tokens[i + 1].Is("CONFLICT")) return i;
            }
        }
        return depth == 0 ? _tokens.Count : throw Lost();
    }

    private int CloseOf(int open)
    {
        var depth = 0;
        for (var i = open; i < _tokens.Count; i++)
        {
            Step();
            if (_tokens[i].IsSymbol('(')) depth++;
            else if (_tokens[i].IsSymbol(')') && --depth == 0) return i;
        }
        throw Lost();
    }

    private void SkipBrackets()
    {
        if (!Now.IsSymbol('(')) throw Lost();
        var end = CloseOf(_at);
        for (; _at < end; _at++)
            if (Now.Is("SELECT")) throw Lost();
        _at = end + 1;
    }

    private void Close()
    {
        if (!TakeSymbol(')')) throw Lost();
    }

    private bool TakeSymbol(char c)
    {
        if (!Now.IsSymbol(c)) return false;
        _at++;
        return true;
    }

    private bool Take(string word)
    {
        if (!Now.Is(word)) return false;
        _at++;
        return true;
    }

    private void Expect(string word)
    {
        if (!Take(word)) throw Lost();
    }

    private void Enter()
    {
        if (++_depth > MaxDepth) throw Violation("The SQL is nested too deeply for strict masking to follow.");
    }

    private void Leave() => _depth--;

    /// <summary>Whatever the SQL is, reading it comes to an end.</summary>
    private void Step()
    {
        if (++_steps > MaxSteps) throw Violation("The SQL is too long for strict masking to follow.");
    }

    // ---- Refusing

    private void Used(string column, string where) =>
        Refuse($"'{Short(column)}' is masked, so it can't be used in {where}. Strict masking lets a masked column only be selected as it is, counted with COUNT, or checked with IS NULL.");

    private void Refuse(string why)
    {
        if (!_lenient) throw Violation(why);
        _hit = true;
    }

    private static ToolException Copy() => Violation("The SQL would copy a masked column to where it isn't masked.");

    private ToolException Lost() => Violation($"Strict masking can't follow this SQL{(Now.Kind == SqlTokenKind.None ? "" : $" from '{Short(Now.Text)}' on")}, and it names masked data. Write it in a plainer way, or leave the masked columns out.");

    private static string Short(string text) => text.Length > 40 ? text[..40] + "…" : text;

    private static bool Match(SqlToken token, HashSet<string> words) => token.Kind == SqlTokenKind.Word && words.Contains(token.Text.ToUpperInvariant());

    private static HashSet<string> Words(string list) => [.. list.Split(' ')];

    /// <summary>Something in FROM, by the name that columns are qualified with.</summary>
    /// <param name="Open">It may have other columns than these.</param>
    private sealed record Source(string? Name, IReadOnlyList<MaskedColumn> Columns, bool Open)
    {
        public bool Masked => Columns.Any(c => c.Mask is not null);
    }

    private sealed class Scope(Scope? parent, bool onlyCtes = false)
    {
        /// <summary>Where a name is looked up next.</summary>
        public Scope? Parent { get; } = onlyCtes ? null : parent;

        public List<Source> Sources { get; } = [];

        /// <summary>inserted, deleted, excluded: reached by name only, and not part of *.</summary>
        public List<Source> Special { get; } = [];

        /// <summary>The select list, for the clauses that can use its aliases.</summary>
        public MaskedResult? Outputs { get; init; }

        /// <summary>A join merged columns, so * has another order.</summary>
        public bool Shuffled { get; set; }

        public Dictionary<string, MaskedResult> Ctes { get; } = [];

        /// <summary>The CTE being read, which may read itself.</summary>
        public string? Self { get; set; }

        /// <summary>CTEs of the same WITH that were not read yet.</summary>
        public HashSet<string> Later { get; } = [];

        public bool SelfRead { get; set; }

        public bool Masked => Sources.Any(s => s.Masked);

        public bool AnyMasked => Masked || Special.Any(s => s.Masked) || (Parent?.AnyMasked ?? false);

        public MaskedResult? Cte(string name)
        {
            var key = MaskedDatabase.Fold(name);
            for (var scope = this; scope is not null; scope = scope.Above)
            {
                if (scope.Later.Contains(key)) throw Violation($"Put the WITH part '{Short(name)}' before the ones that use it.");
                if (scope.Self == key) scope.SelfRead = true;
                if (scope.Ctes.TryGetValue(key, out var found)) return found;
                if (scope.Self == key) return null;
            }
            return null;
        }

        public bool IsSelf(string name)
        {
            for (var scope = this; scope is not null; scope = scope.Above)
                if (scope.Self == MaskedDatabase.Fold(name)) return true;
            return false;
        }

        /// <summary>The sources of that name in the nearest scope that has one.</summary>
        public List<Source> Named(string name)
        {
            for (var scope = this; scope is not null; scope = scope.Parent)
                if (scope.Sources.Concat(scope.Special).Where(s => Same(s.Name, name)).ToList() is { Count: > 0 } found) return found;
            return [];
        }

        public bool Knows(string name) => Named(name).Count > 0;

        private Scope? Above { get; } = parent;
    }
}
