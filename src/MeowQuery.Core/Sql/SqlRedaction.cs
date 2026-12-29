using System.Text;

namespace MeowQuery.Core.Sql;

/// <summary>SQL for the audit log without the values in it (FR-11.2, <c>redact-literals</c>).</summary>
public static class SqlRedaction
{
    /// <summary>Each string becomes '?', each number ?, each comment a space. Text in double quotes stays: it is a name, though SQLite
    /// reads one it doesn't know as a string. Null when the SQL can't be cut into tokens, since what is a value isn't known then.</summary>
    public static string? WithoutLiterals(string sql, SqlDialect dialect)
    {
        List<SqlToken> tokens;
        try
        {
            tokens = SqlLexer.Tokenize(sql, dialect);
        }
        catch (ToolException)
        {
            return null;
        }
        var text = new StringBuilder(sql.Length);
        var end = 0;
        foreach (var token in tokens)
        {
            Gap(token.Start);
            text.Append(token.Kind switch
            {
                SqlTokenKind.String => "'?'",
                SqlTokenKind.Number => "?",
                _ => sql.AsSpan(token.Start, token.End - token.Start),
            });
            end = token.End;
        }
        return text.ToString();

        void Gap(int to)
        {
            var gap = sql.AsSpan(end, to - end);
            if (gap.IsWhiteSpace()) text.Append(gap);
            else text.Append(' ');
        }
    }
}
