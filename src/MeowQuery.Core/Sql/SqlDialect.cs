using MeowQuery.Core.Configuration;

namespace MeowQuery.Core.Sql;

/// <summary>How an engine cuts SQL into tokens, where that differs. Checked against SQL Server 2022 and PostgreSQL 17
/// (2026-12-22): a difference from the server is a way past the read-only check.</summary>
public sealed class SqlDialect
{
    public static readonly SqlDialect TSql = new();
    public static readonly SqlDialect PostgreSql = new();

    private SqlDialect() { }

    public bool IsTSql => this == TSql;

    public static SqlDialect For(DbEngine engine) => engine switch
    {
        DbEngine.SqlServer => TSql,
        DbEngine.PostgreSql => PostgreSql,
        _ => throw new NotSupportedException("SQLite comes with M5."),
    };

    public bool IsWordStart(char c) => IsWordPart(c) && !char.IsDigit(c) && c != '$';

    /// <summary>Everything else separates words, NUL and U+200B included, as on SQL Server. PostgreSQL takes every
    /// non-ASCII character as part of a name, a no-break space too.</summary>
    public bool IsWordPart(char c) => c < 128
        ? char.IsAsciiLetterOrDigit(c) || c is '_' or '$' || (IsTSql && c is ('@' or '#'))
        : !IsTSql || char.IsLetterOrDigit(c);
}
