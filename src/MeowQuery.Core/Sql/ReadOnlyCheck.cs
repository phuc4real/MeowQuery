using System.Text;

namespace MeowQuery.Core.Sql;

/// <summary>Layer 1 of read-only mode (FR-4.1): what isn't on the allow-list is refused. On SQL Server it is the only barrier
/// against SQL that ends MeowQuery's transaction (spike S2).</summary>
internal static class ReadOnlyCheck
{
    /// <summary>T-SQL needs no ';' between statements, so a statement can hide after any other. These are reserved words: they
    /// can't be a name without quotes, so each one, anywhere, is what it looks like.</summary>
    private static readonly HashSet<string> TSqlRefused = Words(
        "ADD ALTER BACKUP BEGIN BULK CHECKPOINT CLOSE COMMIT CREATE DBCC DEALLOCATE DECLARE DELETE DENY DROP DUMP EXEC EXECUTE GRANT IF INSERT INTO " +
        "KILL LOAD MERGE OPEN OPENDATASOURCE OPENQUERY OPENROWSET PRINT RAISERROR RECONFIGURE RESTORE REVERT REVOKE ROLLBACK SAVE SET SETUSER " +
        "SHUTDOWN TRUNCATE UPDATE UPDATETEXT USE WAITFOR WHILE WRITETEXT");

    /// <summary>By name, not by the pattern sp_help*: anyone can create a procedure sp_help_mine. SQL Server runs its own
    /// procedure for these names, whatever a database holds.</summary>
    private static readonly HashSet<string> TSqlProcedures = Words(
        "SP_HELP SP_HELPTEXT SP_HELPINDEX SP_HELPCONSTRAINT SP_HELPDB SP_HELPFILE SP_HELPFILEGROUP SP_HELPROLE SP_HELPROLEMEMBER SP_HELPROTECT " +
        "SP_HELPUSER SP_HELPSTATS SP_HELPTRIGGER SP_HELPLANGUAGE SP_HELPSORT SP_HELPSERVER SP_HELPSRVROLE SP_HELPSRVROLEMEMBER SP_COLUMNS");

    private static readonly HashSet<string> PostgresStarts = Words("SELECT WITH VALUES TABLE SHOW EXPLAIN");
    private static readonly HashSet<string> PostgresDml = Words("INSERT UPDATE DELETE MERGE");

    /// <summary>What a function call can do that a read-only transaction doesn't stop, or that runs SQL kept in a string.</summary>
    private static readonly HashSet<string> PostgresFunctions = Words(
        "SET_CONFIG PG_TERMINATE_BACKEND PG_CANCEL_BACKEND PG_RELOAD_CONF PG_ROTATE_LOGFILE PG_SWITCH_WAL PG_PROMOTE PG_CREATE_RESTORE_POINT " +
        "PG_LOGICAL_EMIT_MESSAGE PG_NOTIFY PG_EXPORT_SNAPSHOT PG_WAL_REPLAY_PAUSE PG_WAL_REPLAY_RESUME PG_BACKUP_START PG_BACKUP_STOP PG_START_BACKUP PG_STOP_BACKUP " +
        "PG_DROP_REPLICATION_SLOT PG_CREATE_PHYSICAL_REPLICATION_SLOT PG_CREATE_LOGICAL_REPLICATION_SLOT PG_REPLICATION_SLOT_ADVANCE " +
        "PG_LOGICAL_SLOT_GET_CHANGES PG_LOGICAL_SLOT_GET_BINARY_CHANGES LO_IMPORT LO_EXPORT LO_UNLINK LO_CREATE LO_CREAT LO_PUT LO_FROM_BYTEA LOWRITE LO_TRUNCATE " +
        "PG_FILE_WRITE PG_FILE_UNLINK PG_FILE_RENAME PG_FILE_SYNC NEXTVAL SETVAL QUERY_TO_XML QUERY_TO_XMLSCHEMA QUERY_TO_XML_AND_XMLSCHEMA CURSOR_TO_XML TS_STAT TS_REWRITE " +
        "BRIN_SUMMARIZE_NEW_VALUES BRIN_SUMMARIZE_RANGE BRIN_DESUMMARIZE_RANGE GIN_CLEAN_PENDING_LIST LO_TRUNCATE64 PG_COPY_PHYSICAL_REPLICATION_SLOT " +
        "PG_COPY_LOGICAL_REPLICATION_SLOT PG_SYNC_REPLICATION_SLOTS PG_LOG_STANDBY_SNAPSHOT PG_LOG_BACKEND_MEMORY_CONTEXTS PG_IMPORT_SYSTEM_COLLATIONS " +
        "PG_NEXTOID PG_ROTATE_LOGFILE_OLD PG_STOP_MAKING_PINNED_OBJECTS");

    private static readonly string[] PostgresFunctionPrefixes = ["DBLINK", "PG_ADVISORY_", "PG_TRY_ADVISORY_", "PG_STAT_RESET", "PG_STAT_STATEMENTS_RESET",
        "PG_REPLICATION_ORIGIN_", "PG_RESTORE_", "PG_CLEAR_", "BINARY_UPGRADE_"];

    public static void Check(SqlStatement statement, SqlDialect dialect)
    {
        foreach (var token in statement.Tokens)
            if (token.Glued)
                throw new ToolException(ErrorCodes.Validation, $"Put a space after the number in '{Short(token.Text)}'. It can be read in more than one way.");
        if (dialect.IsTSql) CheckTSql(statement.Tokens);
        else if (dialect.IsSqlite) CheckSqlite(statement.Tokens);
        else CheckPostgres(statement.Tokens);
    }

    private static void CheckTSql(IReadOnlyList<SqlToken> tokens)
    {
        var first = tokens[0].Is("EXEC") || tokens[0].Is("EXECUTE") ? 1 : 0;
        if (IsAllowedProcedure(tokens, first)) return;
        // Without EXEC, a first word that is no keyword is a procedure call too, so the start matters.
        var start = FirstWord(tokens);
        for (var i = 0; i < tokens.Count; i++)
        {
            var word = Match(tokens[i], TSqlRefused);
            if (word is null)
            {
                if (tokens[i].Is("NEXT") && Next(1).Is("VALUE") && Next(2).Is("FOR")) throw Refuse("NEXT VALUE FOR");
                continue;
            }
            // Join and query hints.
            if (word == "MERGE" && (Next(1).Is("JOIN") || Next(1).Is("UNION"))) continue;
            if (word == "USE" && ((Next(1).Is("HINT") && Next(2).IsSymbol('(')) || (Next(1).Is("PLAN") && Next(2).Kind == SqlTokenKind.String) || (Next(1).Is("PLAN") && Next(2).Is("N")))) continue;
            throw Refuse(word);

            SqlToken Next(int n) => i + n < tokens.Count ? tokens[i + n] : default;
        }
        if (!start.Is("SELECT") && !start.Is("WITH") && !start.Is("VALUES")) throw Refuse(start.Text);
    }

    /// <summary>[EXEC] sp_help 'x', @name = y: a name of the list, then only plain arguments.</summary>
    public static bool IsAllowedProcedure(IReadOnlyList<SqlToken> tokens, int at)
    {
        if (at + 2 < tokens.Count && NameOf(tokens[at]) == "SYS" && tokens[at + 1].IsSymbol('.')) at += 2;
        if (at >= tokens.Count || NameOf(tokens[at]) is not { } name || !TSqlProcedures.Contains(name)) return false;
        // [@name =] value {, …}. Two values with no comma between them would be the start of another statement.
        for (var i = at + 1; i < tokens.Count; i++)
        {
            if (At(i).Kind == SqlTokenKind.Word && At(i).Text[0] == '@' && At(i + 1).IsSymbol('=')) i += 2;
            if (At(i).IsSymbol('-') && At(i + 1).Kind == SqlTokenKind.Number) i++;
            else if (At(i).Is("N") && At(i + 1).Kind == SqlTokenKind.String) i++;
            var value = At(i);
            if (value.Kind is SqlTokenKind.None or SqlTokenKind.Symbol || Match(value, TSqlRefused) is not null) return false;
            if (++i < tokens.Count && (!At(i).IsSymbol(',') || i + 1 == tokens.Count)) return false;
        }
        return true;

        SqlToken At(int i) => i < tokens.Count ? tokens[i] : default;
    }

    private static void CheckPostgres(IReadOnlyList<SqlToken> tokens)
    {
        // An escaped name, U&"…", could spell any option or function refused below.
        for (var i = 0; i + 2 < tokens.Count; i++)
            if (tokens[i].Is("U") && tokens[i + 1].IsSymbol('&') && tokens[i + 2].Kind == SqlTokenKind.QuotedName) throw Refuse("U&\"…\"");
        var start = FirstWord(tokens);
        if (Match(start, PostgresStarts) is not { } word) throw Refuse(start.Text);
        if (word == "EXPLAIN")
        {
            // Without ANALYZE nothing runs, whatever is explained. The options are one (…) or plain words before the statement.
            var inBrackets = tokens.Count > 2 && tokens[1].IsSymbol('(') && !tokens[2].IsSymbol('(') && Match(tokens[2], PostgresStarts) is null;
            var options = inBrackets
                ? tokens.Skip(2).TakeWhile(t => !t.IsSymbol(')'))
                : tokens.Skip(1).TakeWhile(t => Match(t, PostgresStarts) is null && Match(t, PostgresDml) is null);
            if (options.Any(t => NameOf(t) is "ANALYZE" or "ANALYSE")) throw Refuse("EXPLAIN ANALYZE");
            return;
        }
        var hasWith = tokens.Any(t => t.Is("WITH"));
        for (var i = 0; i < tokens.Count; i++)
        {
            var previous = i > 0 ? tokens[i - 1] : default;
            var next = i + 1 < tokens.Count ? tokens[i + 1] : default;
            if (tokens[i].Is("INTO") && !previous.IsSymbol('.')) throw Refuse("SELECT INTO");
            // INSERT, UPDATE and so on can be plain names in PostgreSQL. A WITH can end in a ')' or, with SEARCH and CYCLE, in any
            // name, so there every one that a word follows is refused. A column of that name needs quotes there.
            if ((hasWith || previous.IsSymbol('(')) && Match(tokens[i], PostgresDml) is { } dml && next.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName) throw Refuse(dml);
            if (next.IsSymbol('(') && NameOf(tokens[i]) is { } name
                && (PostgresFunctions.Contains(name) || PostgresFunctionPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal))))
                throw Refuse(name.ToLowerInvariant() + "()");
        }
    }

    private static readonly HashSet<string> SqliteStarts = Words("SELECT WITH VALUES");

    /// <summary>Reserved words, so without quotes each one is what it looks like. REPLACE is a function too, but as a write INTO follows it.</summary>
    private static readonly HashSet<string> SqliteRefused = Words("INSERT UPDATE DELETE INTO");

    private static readonly HashSet<string> SqliteExplained = Words("SELECT WITH VALUES INSERT UPDATE DELETE REPLACE");

    /// <summary>Pragmas that only tell something, when no value is given.</summary>
    private static readonly HashSet<string> SqlitePragmas = Words(
        "APPLICATION_ID AUTO_VACUUM BUSY_TIMEOUT CACHE_SIZE COLLATION_LIST COMPILE_OPTIONS DATA_VERSION DATABASE_LIST ENCODING FOREIGN_KEYS FREELIST_COUNT " +
        "FUNCTION_LIST JOURNAL_MODE JOURNAL_SIZE_LIMIT MAX_PAGE_COUNT MODULE_LIST PAGE_COUNT PAGE_SIZE PRAGMA_LIST QUERY_ONLY RECURSIVE_TRIGGERS SCHEMA_VERSION " +
        "SYNCHRONOUS TEMP_STORE USER_VERSION");

    /// <summary>Pragmas whose value is what to look at, not a new setting.</summary>
    private static readonly HashSet<string> SqliteLookups = Words(
        "TABLE_INFO TABLE_XINFO TABLE_LIST INDEX_LIST INDEX_INFO INDEX_XINFO FOREIGN_KEY_LIST FOREIGN_KEY_CHECK INTEGRITY_CHECK QUICK_CHECK");

    private static readonly HashSet<string> SqliteFunctions = Words("LOAD_EXTENSION FTS3_TOKENIZER");

    /// <summary>SQLite runs inside MeowQuery, and these change it for every source until it ends: a heap limit of 1 fails every later
    /// call, and can't be raised again (spike S6).</summary>
    private static readonly HashSet<string> SqliteProcessPragmas = Words("HARD_HEAP_LIMIT SOFT_HEAP_LIMIT TEMP_STORE_DIRECTORY DATA_STORE_DIRECTORY");

    /// <summary>For every tool, not only the read-only ones.</summary>
    public static void CheckProcess(SqlStatement statement)
    {
        if (statement.Tokens.Any(t => t.Is("PRAGMA")) && statement.Tokens.Select(PragmaName).FirstOrDefault(n => n is not null && SqliteProcessPragmas.Contains(n)) is { } name)
            throw new ToolException(ErrorCodes.Validation, $"PRAGMA {name.ToLowerInvariant()} changes MeowQuery itself, not the database, so no tool takes it. Nothing was executed.");
    }

    /// <summary>A pragma name can be given as a string too: PRAGMA 'hard_heap_limit' = 1 (spike C7).</summary>
    private static string? PragmaName(SqlToken token) =>
        token.Kind == SqlTokenKind.String ? token.Text.Trim('\'').ToUpperInvariant() : NameOf(token);

    private static void CheckSqlite(IReadOnlyList<SqlToken> tokens)
    {
        if (tokens[0].Is("PRAGMA"))
        {
            CheckPragma(tokens);
            return;
        }
        if (tokens[0].Is("EXPLAIN"))
        {
            // Nothing runs, whatever is explained. But a pragma can act while it is being prepared.
            var at = At(1).Is("QUERY") && At(2).Is("PLAN") ? 3 : 1;
            if (Match(At(at), SqliteExplained) is null) throw Refuse($"EXPLAIN {At(at).Text}".Trim());
            return;
        }
        if (Match(tokens[0], SqliteStarts) is null) throw Refuse(tokens[0].Text);
        foreach (var token in tokens)
            if (Match(token, SqliteRefused) is { } word) throw Refuse(word);
        if (SqliteFunction(tokens) is { } function) throw Refuse(function);

        SqlToken At(int i) => i < tokens.Count ? tokens[i] : default;
    }

    /// <summary>PRAGMA [schema.]name, or name(value) for those that look something up.</summary>
    private static void CheckPragma(IReadOnlyList<SqlToken> tokens)
    {
        var at = tokens.Count > 2 && tokens[2].IsSymbol('.') ? 3 : 1;
        var name = at < tokens.Count ? NameOf(tokens[at]) : null;
        var rest = tokens.Count - at - 1;
        var lookup = name is not null && SqliteLookups.Contains(name);
        if (name is not null && rest == 0 && (lookup || SqlitePragmas.Contains(name))) return;
        if (lookup && rest == 3 && tokens[at + 1].IsSymbol('(') && tokens[at + 2].Kind != SqlTokenKind.Symbol && tokens[at + 3].IsSymbol(')')) return;
        throw Refuse($"PRAGMA {name?.ToLowerInvariant()}{(rest > 0 ? " with a value" : "")}");
    }

    /// <summary>A function that loads code, or a pragma in the shape of a table that isn't on the lists.</summary>
    private static string? SqliteFunction(IReadOnlyList<SqlToken> tokens)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            if (NameOf(tokens[i]) is not { } name) continue;
            if (SqliteFunctions.Contains(name) && i + 1 < tokens.Count && tokens[i + 1].IsSymbol('(')) return name.ToLowerInvariant() + "()";
            if (name.StartsWith("PRAGMA_", StringComparison.Ordinal) && !SqlitePragmas.Contains(name[7..]) && !SqliteLookups.Contains(name[7..])) return name.ToLowerInvariant();
        }
        return null;
    }

    private static readonly HashSet<string> ExplainStarts = Words("SELECT WITH INSERT UPDATE DELETE MERGE");

    /// <summary>What a statement of <see cref="ExplainStarts"/> may hold. Under SHOWPLAN nothing runs (spike S3), but analyze runs the
    /// statement for real in a transaction that is rolled back, and T-SQL needs no ';' before the next statement: none may end that
    /// transaction (COMMIT, EXEC of SQL that does), or act outside it (DBCC, CHECKPOINT, OPENROWSET). Another write inside it is
    /// rolled back with the rest.</summary>
    private static readonly HashSet<string> SetWord = Words("SET");

    private static readonly HashSet<string> TSqlExplainRefused = [.. TSqlRefused.Except(Words("INSERT UPDATE DELETE MERGE INTO SET"))];

    /// <summary>Exactly one statement that explain_sql takes (FR-2.5): <c>SELECT</c>, <c>WITH</c>, <c>INSERT</c>, <c>UPDATE</c>,
    /// <c>DELETE</c> or <c>MERGE</c>, for estimated and actual plans alike. Writes are allowed: the connector keeps them from
    /// running, or rolls them back.</summary>
    public static void CheckExplain(SqlStatement statement, SqlDialect dialect)
    {
        foreach (var token in statement.Tokens)
            if (token.Glued)
                throw new ToolException(ErrorCodes.Validation, $"Put a space after the number in '{Short(token.Text)}'. It can be read in more than one way.");
        var tokens = statement.Tokens;
        var start = FirstWord(tokens);
        if (Match(start, ExplainStarts) is null) throw NotExplainable(start.Text);
        if (dialect.IsTSql)
        {
            var updates = false;
            for (var i = 0; i < tokens.Count; i++)
            {
                updates |= tokens[i].Is("UPDATE");
                var word = Match(tokens[i], TSqlExplainRefused);
                // SET belongs to an UPDATE, of its own or in a MERGE. Anywhere else it starts a statement of its own.
                if (word is null && !updates && Match(tokens[i], SetWord) is not null) word = "SET";
                if (word is null) continue;
                if (word == "USE" && ((Next(1).Is("HINT") && Next(2).IsSymbol('(')) || (Next(1).Is("PLAN") && Next(2).Kind == SqlTokenKind.String) || (Next(1).Is("PLAN") && Next(2).Is("N")))) continue;
                throw NotExplainable(word);

                SqlToken Next(int n) => i + n < tokens.Count ? tokens[i + n] : default;
            }
            return;
        }
        if (dialect.IsSqlite)
        {
            // It does need the ';', and a call has one statement.
            if (SqliteFunction(tokens) is { } function) throw NotExplainable(function);
            return;
        }
        for (var i = 0; i + 2 < tokens.Count; i++)
            if (tokens[i].Is("U") && tokens[i + 1].IsSymbol('&') && tokens[i + 2].Kind == SqlTokenKind.QuotedName) throw NotExplainable("U&\"…\"");
        // Functions that act outside the transaction. nextval is left: a sequence that moves is one of the documented side effects,
        // and a serial column calls it anyway.
        for (var i = 0; i + 1 < tokens.Count; i++)
            if (tokens[i + 1].IsSymbol('(') && NameOf(tokens[i]) is { } name && name != "NEXTVAL"
                && (PostgresFunctions.Contains(name) || PostgresFunctionPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal))))
                throw NotExplainable(name.ToLowerInvariant() + "()");
    }

    private static ToolException NotExplainable(string what) =>
        new(ErrorCodes.Validation, $"explain_sql takes one SELECT, WITH, INSERT, UPDATE, DELETE or MERGE statement, and '{Short(what)}' is not allowed in it. Nothing was executed.");

    /// <summary>The first token, past any '(' as in (SELECT 1) UNION ….</summary>
    private static SqlToken FirstWord(IReadOnlyList<SqlToken> tokens) => tokens.SkipWhile(t => t.IsSymbol('(')).DefaultIfEmpty(tokens[0]).First();

    private static string? NameOf(SqlToken token) => token.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName ? token.Text.ToUpperInvariant() : null;

    /// <summary>The word of the set that a token is, or could be taken for: full-width letters, or a keyword stuck to a
    /// character that a server might not count as a letter.</summary>
    private static string? Match(SqlToken token, HashSet<string> set)
    {
        if (token.Kind != SqlTokenKind.Word) return null;
        var word = token.Text.ToUpperInvariant();
        if (set.Contains(word)) return word;
        if (System.Text.Ascii.IsValid(word)) return null;
        var plain = new string(token.Text.Select(c => c < 128 ? c : ' ').ToArray()).ToUpperInvariant();
        return plain.Split(' ', StringSplitOptions.RemoveEmptyEntries).Append(Normalize(token.Text)).FirstOrDefault(set.Contains);
    }

    private static string Normalize(string text)
    {
        try { return text.Normalize(NormalizationForm.FormKC).ToUpperInvariant(); }
        catch (ArgumentException) { return text; } // A lone surrogate.
    }

    private static ToolException Refuse(string what) =>
        new(ErrorCodes.ReadOnlyViolation, $"'{Short(what)}' is not allowed on a read-only tool. Nothing was executed.");

    private static string Short(string text) => text.Length > 40 ? text[..40] + "…" : text;

    private static HashSet<string> Words(string list) => [.. list.Split(' ')];
}
