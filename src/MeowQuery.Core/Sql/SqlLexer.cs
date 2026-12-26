using System.Text.RegularExpressions;

namespace MeowQuery.Core.Sql;

/// <summary><see cref="None"/> is the default token: past the end.</summary>
public enum SqlTokenKind { None, Word, QuotedName, String, Number, Symbol }

/// <param name="Text">As written. For a <see cref="SqlTokenKind.QuotedName"/>, the name without its quotes.</param>
/// <param name="Glued">A number that runs into the next word, such as <c>1INSERT</c>, which engines cut in different ways.</param>
public readonly record struct SqlToken(SqlTokenKind Kind, string Text, int Start, int End, bool Glued = false)
{
    public bool Is(string word) => Kind == SqlTokenKind.Word && Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    public bool IsSymbol(char c) => Kind == SqlTokenKind.Symbol && Text[0] == c;
}

/// <summary>Cuts SQL into tokens without its comments (FR-2.3). Each symbol is one character.</summary>
public static partial class SqlLexer
{
    /// <exception cref="ToolException">A string, quoted name or comment without its end, or text that SQLite would read in another way.</exception>
    public static List<SqlToken> Tokenize(string sql, SqlDialect dialect)
    {
        // SQLite's driver never comes back from a NUL (spike S6).
        if (dialect.IsSqlite && sql.Contains('\0')) throw new ToolException(ErrorCodes.Validation, "The SQL has a NUL character. Nothing was executed.");
        var tokens = new List<SqlToken>();
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            var start = i;
            if (c == '-' && next == '-') i = LineEnd(sql, i, dialect);
            else if (c == '/' && next == '*') i = BlockCommentEnd(sql, i, nests: !dialect.IsSqlite);
            else if (c == '\'') Add(SqlTokenKind.String, StringEnd(sql, i, escapes: false));
            else if (dialect.IsPostgres && c is ('e' or 'E') && next == '\'') Add(SqlTokenKind.String, EscapeStringEnd(sql, i + 1));
            else if (c == '"') AddName('"');
            else if (c == '[' && !dialect.IsPostgres) AddName(']');
            else if (c == '`' && dialect.IsSqlite) AddName('`');
            // A ':' that runs into another ':' can't begin a ':'-parameter, so it's a plain symbol: don't scan the run (it made the lexer O(n²), spike C8).
            else if (dialect.IsSqlite && c is '$' or '@' or ':' or '#' && !(c == ':' && next == ':') && HasBrackets(sql, i, dialect))
                throw new ToolException(ErrorCodes.Validation, "A parameter name with '(' in it is not supported. Nothing was executed.");
            else if (c == '$' && dialect.IsPostgres && DollarTag(sql, i, dialect) is { } tag)
            {
                var close = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                if (close < 0) throw Unterminated($"dollar-quoted string {tag}", sql, i);
                Add(SqlTokenKind.String, close + tag.Length);
            }
            else if (char.IsAsciiDigit(c) || (c == '.' && char.IsAsciiDigit(next) && !AfterName())) AddNumber();
            else if (dialect.IsWordStart(c))
            {
                while (i < sql.Length && dialect.IsWordPart(sql[i])) i++;
                tokens.Add(new SqlToken(SqlTokenKind.Word, sql[start..i], start, i));
            }
            else if (char.IsWhiteSpace(c) || char.IsControl(c) || c == '\u200b') i++;
            else Add(SqlTokenKind.Symbol, i + 1);

            void Add(SqlTokenKind kind, int end)
            {
                tokens.Add(new SqlToken(kind, sql[start..end], start, end));
                i = end;
            }

            void AddName(char close)
            {
                // In SQLite the first ']' ends a name.
                var doubles = !(close == ']' && dialect.IsSqlite);
                var end = QuotedEnd(sql, start, close, doubles);
                var name = sql[(start + 1)..(end - 1)];
                tokens.Add(new SqlToken(SqlTokenKind.QuotedName, doubles ? name.Replace($"{close}{close}", $"{close}", StringComparison.Ordinal) : name, start, end));
                i = end;
            }

            void AddNumber()
            {
                // Everything that could belong to the number, then a check that it is one.
                while (i < sql.Length && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] is '_' or '.' || (i > start && sql[i] is ('+' or '-') && sql[i - 1] is ('e' or 'E') && !IsHex(start)))) i++;
                var text = sql[start..i];
                // "1e-" takes in the sign of "1e--comment", so a '-' that starts a comment is given back.
                if (text.EndsWith('-') && i < sql.Length && sql[i] == '-') text = sql[start..--i];
                var glued = !Number().IsMatch(text) || (i < sql.Length && dialect.IsWordPart(sql[i]) && sql[i] != '$');
                tokens.Add(new SqlToken(SqlTokenKind.Number, text, start, i, glued));
            }

            bool IsHex(int at) => sql[at] == '0' && at + 1 < sql.Length && sql[at + 1] is ('x' or 'X');

            bool AfterName() => tokens.Count > 0 && tokens[^1].End == start && tokens[^1].Kind is (SqlTokenKind.Word or SqlTokenKind.QuotedName);
        }
        return tokens;
    }

    /// <summary>CR ends a comment too, but not on SQLite.</summary>
    private static int LineEnd(string sql, int i, SqlDialect dialect)
    {
        var end = dialect.IsSqlite ? sql.AsSpan(i).IndexOf('\n') : sql.AsSpan(i).IndexOfAny('\r', '\n');
        return end < 0 ? sql.Length : i + end;
    }

    /// <summary>SQLite's <c>$name(…)</c> takes whatever is in the brackets, a quote too, as part of the name.</summary>
    private static bool HasBrackets(string sql, int start, SqlDialect dialect)
    {
        var letters = 0;
        for (var i = start + 1; i < sql.Length; i++)
        {
            if (dialect.IsWordPart(sql[i])) letters++;
            else if (sql[i] == ':' && i + 1 < sql.Length && sql[i + 1] == ':') i++;
            else return sql[i] == '(' && letters > 0;
        }
        return false;
    }

    /// <summary>Comments nest on SQL Server and PostgreSQL.</summary>
    private static int BlockCommentEnd(string sql, int start, bool nests)
    {
        var depth = 0;
        for (var i = start; i + 1 < sql.Length; i++)
        {
            if (sql[i] == '/' && sql[i + 1] == '*' && (nests || depth == 0)) { depth++; i++; }
            else if (sql[i] == '*' && sql[i + 1] == '/')
            {
                i++;
                if (--depth == 0) return i + 1;
            }
        }
        throw Unterminated("comment", sql, start);
    }

    private static int StringEnd(string sql, int start, bool escapes)
    {
        for (var i = start + 1; i < sql.Length; i++)
        {
            if (escapes && sql[i] == '\\') i++;
            else if (sql[i] == '\'')
            {
                if (i + 1 < sql.Length && sql[i + 1] == '\'') i++;
                else return i + 1;
            }
        }
        throw Unterminated("string", sql, start);
    }

    /// <summary>PostgreSQL's <c>E'…'</c>. A string that goes on after a line break keeps its backslash rules.</summary>
    private static int EscapeStringEnd(string sql, int quote)
    {
        while (true)
        {
            var end = StringEnd(sql, quote, escapes: true);
            var i = end;
            var newLine = false;
            while (i < sql.Length)
            {
                if (sql[i] is '\r' or '\n') { newLine = true; i++; }
                else if (sql[i] is ' ' or '\t' or '\f' or '\v') i++;
                else if (sql[i] == '-' && i + 1 < sql.Length && sql[i + 1] == '-') i = LineEnd(sql, i, SqlDialect.PostgreSql);
                else break;
            }
            if (!newLine || i >= sql.Length || sql[i] != '\'') return end;
            quote = i;
        }
    }

    private static int QuotedEnd(string sql, int start, char close, bool doubles)
    {
        for (var i = start + 1; i < sql.Length; i++)
        {
            if (sql[i] != close) continue;
            if (doubles && i + 1 < sql.Length && sql[i + 1] == close) i++;
            else return i + 1;
        }
        throw Unterminated("quoted name", sql, start);
    }

    private static string? DollarTag(string sql, int start, SqlDialect dialect)
    {
        var i = start + 1;
        while (i < sql.Length && sql[i] != '$' && dialect.IsWordPart(sql[i])) i++;
        if (i >= sql.Length || sql[i] != '$' || char.IsAsciiDigit(sql[start + 1])) return null;
        return sql[start..(i + 1)];
    }

    private static ToolException Unterminated(string what, string sql, int at) =>
        new(ErrorCodes.Validation, $"Line {sql.AsSpan(0, at).Count('\n') + 1}: a {what} has no end.");

    [GeneratedRegex(@"\A(0[xX][0-9a-fA-F]*|(\d+(_\d+)*(\.\d*)?|\.\d+)([eE][+-]?\d+)?)\z")]
    private static partial Regex Number();
}
