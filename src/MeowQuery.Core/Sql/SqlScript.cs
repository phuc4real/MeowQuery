namespace MeowQuery.Core.Sql;

/// <param name="Text">From its first token to its last, without the ';'.</param>
public sealed record SqlStatement(string Text, IReadOnlyList<SqlToken> Tokens)
{
    /// <summary>Whether layer 1 would let it pass. Cancelling any other statement half-way could undo or skip its writes.</summary>
    public bool OnlyReads(SqlDialect dialect)
    {
        try
        {
            ReadOnlyCheck.Check(this, dialect);
            return true;
        }
        catch (ToolException)
        {
            return false;
        }
    }
}

/// <summary>Cuts a call's SQL into statements at ';', and on SQL Server at a line that is only GO (FR-2.3).</summary>
public static class SqlScript
{
    /// <exception cref="ToolException">SQL that must not reach the database: malformed, GO with a count, or a write on a read-only tool.</exception>
    public static IReadOnlyList<SqlStatement> Parse(string sql, SqlDialect dialect, bool readOnly)
    {
        var tokens = SqlLexer.Tokenize(sql, dialect);
        var statements = Batches(sql, tokens, dialect).SelectMany(batch => Split(sql, batch, dialect)).ToList();
        if (statements.Count == 0) throw new ToolException(ErrorCodes.Validation, "The SQL has no statement.");
        if (dialect.IsSqlite)
            foreach (var statement in statements) ReadOnlyCheck.CheckProcess(statement);
        if (readOnly)
            foreach (var statement in statements) ReadOnlyCheck.Check(statement, dialect);
        return statements;
    }

    /// <summary>The one statement of an explain_sql call (FR-2.5).</summary>
    /// <exception cref="ToolException">Not exactly one statement, or one that explain_sql doesn't take.</exception>
    public static SqlStatement ParseExplain(string sql, SqlDialect dialect)
    {
        var statements = Parse(sql, dialect, readOnly: false);
        if (statements.Count > 1)
            throw new ToolException(ErrorCodes.Validation, $"explain_sql takes exactly one statement, and this SQL has {statements.Count}. Nothing was executed.");
        ReadOnlyCheck.CheckExplain(statements[0], dialect);
        return statements[0];
    }

    /// <summary>The server has no GO: it is the client that cuts there, as sqlcmd does. A comment may share its line.</summary>
    private static IEnumerable<List<SqlToken>> Batches(string sql, List<SqlToken> tokens, SqlDialect dialect)
    {
        var first = 0;
        for (var i = 0; dialect.IsTSql && i < tokens.Count; i++)
        {
            if (!tokens[i].Is("GO") || (i > 0 && !LineBreakBetween(tokens[i - 1], tokens[i]))) continue;
            var counted = i + 1 < tokens.Count && tokens[i + 1].Kind == SqlTokenKind.Number && !LineBreakBetween(tokens[i], tokens[i + 1]);
            var last = counted ? i + 1 : i;
            var ends = last + 1 < tokens.Count && tokens[last + 1].IsSymbol(';') && !LineBreakBetween(tokens[last], tokens[last + 1]);
            if (!ends && last + 1 < tokens.Count && !LineBreakBetween(tokens[last], tokens[last + 1])) continue;
            if (counted) throw new ToolException(ErrorCodes.Validation, "`GO` with a count is not supported: write the batch as often as it should run. Nothing was executed.");
            if (ends) throw new ToolException(ErrorCodes.Validation, "`GO` must be alone on its line, without a ';'. Nothing was executed.");
            yield return tokens[first..i];
            first = i + 1;
        }
        yield return tokens[first..];

        bool LineBreakBetween(SqlToken a, SqlToken b) => sql.AsSpan(a.End, b.Start - a.End).IndexOfAny('\r', '\n') >= 0;
    }

    private static List<SqlStatement> Split(string sql, List<SqlToken> tokens, SqlDialect dialect)
    {
        var statements = new List<SqlStatement>();
        var first = 0;
        var depth = 0;
        var declares = false;
        for (var i = 0; i <= tokens.Count; i++)
        {
            if (i < tokens.Count)
            {
                depth = Depth(i);
                declares |= tokens[i].Is("DECLARE");
                if (!tokens[i].IsSymbol(';') || depth > 0 || KeepsGoing(i)) continue;
            }
            if (i > first) statements.Add(new SqlStatement(sql[tokens[first].Start..tokens[i - 1].End], tokens[first..i]));
            first = i + 1;
            depth = 0;
            declares = false;
        }
        return statements;

        // Inside BEGIN … END a ';' doesn't end the statement. In PostgreSQL only a CREATE FUNCTION body has one (BEGIN ATOMIC),
        // in SQLite only a CREATE TRIGGER.
        int Depth(int i)
        {
            var token = tokens[i];
            // A ';' inside brackets separates nothing at the top level: CREATE RULE … DO ALSO (a; b) is one statement (spike D9).
            if (token.IsSymbol('(')) return depth + 1;
            if (token.IsSymbol(')')) return depth > 0 ? depth - 1 : depth;
            if (token.Is("BEGIN"))
            {
                var next = i + 1 < tokens.Count ? tokens[i + 1] : default;
                var block = dialect.IsTSql
                    ? !(next.Is("TRAN") || next.Is("TRANSACTION") || next.Is("DISTRIBUTED") || next.Is("DIALOG") || next.Is("CONVERSATION"))
                    : tokens[first].Is("CREATE") && (dialect.IsSqlite ? tokens.Skip(first + 1).Take(2).Any(t => t.Is("TRIGGER")) : next.Is("ATOMIC"));
                return block ? depth + 1 : depth;
            }
            if (depth > 0 && token.Is("CASE")) return depth + 1;
            return depth > 0 && token.Is("END") && !(i + 1 < tokens.Count && tokens[i + 1].Is("CONVERSATION")) ? depth - 1 : depth;
        }

        // T-SQL that a cut would change: a module's body, a variable's life, IF … ; ELSE. DECLARE and IF may follow another
        // statement with no ';'. A read-only tool refuses these words anywhere, so nothing hides in the longer statement.
        bool KeepsGoing(int i)
        {
            if (!dialect.IsTSql || i + 1 >= tokens.Count) return false;
            var start = tokens[first];
            if (declares || tokens[i + 1].Is("ELSE")) return true;
            return (start.Is("CREATE") || start.Is("ALTER"))
                && tokens.Skip(first + 1).Take(3).Any(t => t.Is("PROC") || t.Is("PROCEDURE") || t.Is("FUNCTION") || t.Is("TRIGGER"));
        }
    }
}
