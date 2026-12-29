using System.Text.RegularExpressions;
using MeowQuery.Core.Configuration;

namespace MeowQuery.Core.Masking;

/// <summary>A table or view column that a result column shows.</summary>
/// <param name="Exact">False when the table says little about where the data is from (a temporary table, a view that the engine
/// doesn't look behind): rules then match by the column's name too.</param>
public sealed record ColumnOrigin(string Schema, string Table, string Column, bool Exact = true)
{
    public override string ToString() => $"{Schema}.{Table}.{Column}";
}

/// <summary>Finds the columns to mask (FR-10): the most specific rule, or else a preset unless excluded. An expression
/// such as UPPER(email) has no origin, and is matched only by the name it has in the result: strict mode refuses it before it runs.</summary>
public sealed class MaskingEngine
{
    public const string BestEffortNotice = "Masking.Mode is best-effort: expressions and conditions can show masked values, so do not use it with real PII.";
    public const string StrictNotice = "Masking is a guardrail, not access control: also limit the login in the database (column permissions, views) where there is real PII.";

    /// <summary>FR-10.2, written without '_', '-' and spaces, as the names are compared.</summary>
    private static readonly (string[] Names, string[] Endings, MaskingStrategy Strategy, int First, int Last)[] Pii =
    [
        (["email", "emailaddress"], ["email"], MaskingStrategy.Email, 0, 0),
        (["phone", "phonenumber", "mobile"], ["phone"], MaskingStrategy.Partial, 0, 4),
        (["ssn", "nationalid", "passportnumber", "taxid", "citizenid", "idcardnumber"], [], MaskingStrategy.Full, 0, 0),
        (["firstname", "lastname", "fullname", "middlename", "customername", "contactname"], [], MaskingStrategy.Partial, 1, 0),
        (["dob", "dateofbirth", "birthdate", "birthday"], [], MaskingStrategy.RedactType, 0, 0),
        (["streetaddress", "addressline1", "addressline2", "homeaddress", "postalcode", "zipcode"], [], MaskingStrategy.Full, 0, 0),
        (["ipaddress", "clientip"], [], MaskingStrategy.Full, 0, 0),
        (["cardnumber", "creditcard", "pan"], [], MaskingStrategy.Partial, 0, 4),
    ];

    private readonly bool _pii;
    private readonly bool _piiVi;
    private readonly string _salt;
    private readonly List<(Pattern Pattern, MaskingRule Rule)> _rules;
    private readonly List<Pattern> _exclude;

    private MaskingEngine(MaskingConfig config)
    {
        Strict = config.Strict;
        _pii = config.PiiPreset;
        _piiVi = config.PiiViPreset;
        _salt = config.HashSalt ?? "";
        // Most specific first: more parts without a '*', then more characters that are not '*', then the order of the config.
        _rules = config.Rules.Select(r => (Pattern: new Pattern(r.Match), Rule: r)).OrderByDescending(r => r.Pattern.ExactParts).ThenByDescending(r => r.Pattern.Letters).ToList();
        _exclude = config.Exclude.Select(e => new Pattern(e)).ToList();
    }

    /// <summary>Null when masking is off.</summary>
    public static MaskingEngine? For(MaskingConfig config) => config.Enabled ? new MaskingEngine(config) : null;

    public bool Strict { get; }

    /// <summary>Whether anything of the source can be masked.</summary>
    public bool Covers(string source) => _pii || _piiVi || _rules.Any(r => r.Pattern.IsOf(source));

    /// <summary>What strict mode needs to know of a source, worked out from its catalog.</summary>
    public MaskedDatabase Database(string source, Sql.SqlDialect dialect, DbCatalog catalog) => new(this, source, dialect, catalog);

    /// <param name="name">The column's name in the result.</param>
    /// <param name="origins">Where it comes from; more than one for a view, which is matched by its own name and by its table's.
    /// Empty when the engine can't say.</param>
    public ColumnMask? Find(string source, string name, IReadOnlyList<ColumnOrigin> origins)
    {
        var shown = origins.Count > 0 ? origins[0].ToString() : name;
        foreach (var (pattern, rule) in _rules)
            if (origins.Any(o => pattern.Matches(source, o)) || (origins.All(o => !o.Exact) && origins.Select(o => o.Column).Append(name).Any(n => pattern.MatchesName(source, n))))
                return new ColumnMask(shown, rule.Strategy, rule.KeepFirst, rule.KeepLast, _salt);
        if (origins.Any(o => _exclude.Any(e => e.Matches(source, o)))) return null;
        // Without an origin, an exclusion of one table's column could be about another one.
        if (origins.Count == 0 && _exclude.Any(e => e.AnyTable && e.MatchesName(source, name))) return null;
        foreach (var candidate in origins.Count > 0 ? origins.Select(o => o.Column) : [name])
            if (Preset(candidate) is var (strategy, first, last)) return new ColumnMask(shown, strategy, first, last, _salt);
        return null;
    }

    private (MaskingStrategy Strategy, int First, int Last)? Preset(string column)
    {
        if (_pii)
        {
            var plain = Plain(column);
            foreach (var (names, endings, strategy, first, last) in Pii)
                if (names.Contains(plain) || endings.Any(e => EndsWithField(column, e))) return (strategy, first, last);
        }
        return _piiVi ? VietnameseColumns.Find(column) : null;
    }

    /// <summary>The docs promise <c>*_phone</c>, not <c>headphone</c> (spike D4): the ending is the column's last field, so it stands
    /// alone or follows a separator or a camelCase hump.</summary>
    private static bool EndsWithField(string name, string ending)
    {
        if (name.Length < ending.Length || !name.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) return false;
        if (name.Length == ending.Length) return true;
        var before = name[name.Length - ending.Length - 1];
        return before is '_' or '-' or ' ' || (char.IsLower(before) && char.IsUpper(name[name.Length - ending.Length]));
    }

    internal bool IsExcluded(string source, ColumnOrigin origin) => _exclude.Any(e => e.Matches(source, origin));

    /// <summary>For a column whose origin should be known but could not be read: hiding too much is the safe side.</summary>
    public ColumnMask Unknown(string name) => new(name, MaskingStrategy.Full, 0, 0, _salt);

    private static string Plain(string name) => string.Concat(name.Where(c => c is not ('_' or '-' or ' '))).ToLowerInvariant();

    /// <summary>source.schema.table.column, each part with '*' for any text.</summary>
    private sealed class Pattern
    {
        private readonly string[] _texts;
        private readonly Regex[] _parts;

        public Pattern(string match)
        {
            _texts = match.Split('.');
            _parts = [.. _texts.Select(p => new Regex(@"\A" + Regex.Escape(p).Replace(@"\*", ".*", StringComparison.Ordinal) + @"\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking))];
        }

        public int ExactParts => _texts.Count(t => !t.Contains('*'));

        public int Letters => _texts.Sum(t => t.Count(c => c != '*'));

        public bool IsOf(string source) => _parts[0].IsMatch(source);

        public bool AnyTable => _texts[1] == "*" && _texts[2] == "*";

        public bool Matches(string source, ColumnOrigin origin) =>
            _parts[0].IsMatch(source) && _parts[1].IsMatch(origin.Schema) && _parts[2].IsMatch(origin.Table) && _parts[3].IsMatch(origin.Column);

        /// <summary>When the table is not known. A rule for every column of one table would then match all there is, COUNT(*)
        /// included, so it doesn't count.</summary>
        public bool MatchesName(string source, string column) => (_texts[3] != "*" || AnyTable) && _parts[0].IsMatch(source) && _parts[3].IsMatch(column);
    }
}
