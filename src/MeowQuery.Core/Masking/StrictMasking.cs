using System.Text.RegularExpressions;
using MeowQuery.Core.Sql;

namespace MeowQuery.Core.Masking;

/// <summary>The masks of a statement's result sets, taken one by one as they arrive.</summary>
public sealed class ResultMasks
{
    private readonly IReadOnlyList<MaskedResult> _results;
    private int _next;

    internal ResultMasks(IReadOnlyList<MaskedResult> results) => _results = results;

    /// <summary>For the next result set: what to do with each of its columns. Null for a column that nothing is known of, which then
    /// goes by its origin and name as in best-effort mode.</summary>
    /// <param name="whole">Hides a column.</param>
    internal ColumnMask?[] Next(IReadOnlyList<string> names, Func<string, ColumnMask> whole)
    {
        var result = _next < _results.Count ? _results[_next] : null;
        _next++;
        // One more than the SQL has (a trigger's), or another shape than expected: what it shows isn't known.
        if (result is null || (!result.Open && result.Columns.Count != names.Count)) return [.. names.Select(whole)];
        if (!result.Open) return [.. result.Columns.Select(c => c.Mask)];
        return [.. names.Select(n =>
        {
            var fold = MaskedDatabase.Fold(n);
            if (result.Columns.FirstOrDefault(c => c.Mask is not null && MaskedDatabase.Fold(c.Name) == fold)?.Mask is { } mask) return mask;
            // A result column we didn't account for, such as a duplicate the engine renamed to "mail:1" after USING, is masked when
            // the result has masked columns: it may be one of them under a new name.
            return result.Masked && !result.Columns.Any(c => MaskedDatabase.Fold(c.Name) == fold) ? whole(n) : null;
        })];
    }
}

/// <summary>Strict masking (FR-10.5) for one call. The connector gives it the database's catalog, then asks before each statement.</summary>
public sealed partial class StrictMasking(MaskingEngine engine, string source, SqlDialect dialect, IReadOnlyList<SqlStatement> statements)
{
    private MaskedDatabase? _database;

    public MaskedDatabase Read(DbCatalog catalog) => engine.Database(source, dialect, catalog);

    /// <summary>Checks the whole call, so that nothing runs when a part of it is refused.</summary>
    /// <exception cref="ToolException">MASKING_VIOLATION.</exception>
    public void Use(MaskedDatabase database)
    {
        _database = database;
        foreach (var statement in statements) database.Check(statement);
    }

    /// <summary>After a statement that may have changed tables or views.</summary>
    public void Renew(MaskedDatabase database) => _database = database;

    /// <summary>The masks of the statement's results. Null when it names nothing that is masked.</summary>
    /// <exception cref="ToolException">MASKING_VIOLATION.</exception>
    public ResultMasks? Check(SqlStatement statement) =>
        (_database ?? throw new InvalidOperationException("The catalog was not read.")).Check(statement) is { } results ? new ResultMasks(results) : null;

    /// <summary>An error or a message of the database, without the values that it may quote: "converting the nvarchar value 'x'".
    /// What is a name of the database or stands in the call's own SQL stays.</summary>
    public string Redact(string text)
    {
        if (_database is not { HasMasks: true } database || !statements.Any(database.Touched)) return text;
        // A value is redacted even when it stands in the call's own SQL: otherwise a guess written in a comment, confirmed by
        // whether the error quotes it back, is an oracle for a masked value.
        text = Email().Replace(text, _ => Redactor);
        foreach (var quote in new[] { '\'', '"' })
        {
            // With a quote inside a value it isn't clear where the value ends.
            if (text.Count(c => c == quote) % 2 == 1 && text.IndexOf(quote) is var first && text.LastIndexOf(quote) is var last && first < last)
                text = text[..(first + 1)] + Redactor + text[last..];
        }
        text = Quoted().Replace(text, m => IsKnown(m.Value[1..^1]) ? m.Value : $"{m.Value[0]}{Redactor}{m.Value[^1]}");
        return KeyValue().Replace(text, m => IsKnown(m.Groups[2].Value) ? m.Value : $"{m.Groups[1].Value}({Redactor})");

        bool IsKnown(string value) => value.Trim() is "" or Redactor || value.Split('.').All(p => database.IsName(p.Trim('[', ']', '"')));
    }

    private const string Redactor = "***";

    [GeneratedRegex(@"[^\s'""(),;:<>]+@[^\s'""(),;:<>]+")]
    private static partial Regex Email();

    [GeneratedRegex("'[^']*'|\"[^\"]*\"")]
    private static partial Regex Quoted();

    /// <summary>"The duplicate key value is (x, y)."</summary>
    [GeneratedRegex(@"(value is |=)\((.*)\)", RegexOptions.Singleline)]
    private static partial Regex KeyValue();
}
