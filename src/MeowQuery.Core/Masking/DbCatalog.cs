namespace MeowQuery.Core.Masking;

/// <summary>What strict masking has to know of a database (FR-10.5): its tables and views with their columns, and the text of what
/// can hide a column behind another name.</summary>
public sealed record DbCatalog(IReadOnlyList<DbRelation> Relations, IReadOnlyList<DbRoutine> Routines)
{
    /// <summary>Other databases and linked servers that a name may start with (SQL Server). What they hold isn't known.</summary>
    public IReadOnlyCollection<string> Elsewhere { get; init; } = [];

    /// <summary>Names of this database that stand for something in another one, as a synonym can.</summary>
    public IReadOnlyCollection<string> Links { get; init; } = [];

    /// <summary>Names that an error message may show: constraints, indexes.</summary>
    public IReadOnlyCollection<string> OtherNames { get; init; } = [];
}

/// <param name="Computed">The expression of a computed column.</param>
/// <param name="Hidden">Left out of <c>SELECT *</c>.</param>
public sealed record DbColumn(string Name, string? Computed = null, bool Hidden = false);

/// <summary>A table or a view.</summary>
public sealed record DbRelation(string Schema, string Name, IReadOnlyList<DbColumn> Columns)
{
    public bool IsView { get; init; }

    /// <summary>A view's SQL. Null when the login may not read it, and then every column of the view is masked.</summary>
    public string? Definition { get; init; }

    /// <summary>Tables whose rows this one also shows: the parent of a partition, the table of a history table, a synonym's target.</summary>
    public IReadOnlyList<(string Schema, string Name)> Bases { get; init; } = [];

    /// <summary>Another name for its base, with no columns of its own.</summary>
    public bool IsSynonym { get; init; }

    /// <summary>Holds its base's data under other column names, as the tables behind SQLite's full-text search do.</summary>
    public bool IsShadow { get; init; }

    /// <summary>Its name says little about where the data is from, so rules match by the column's name too.</summary>
    public bool IsTemporary { get; init; }
}

/// <summary>A function or a procedure.</summary>
/// <param name="Definition">Null when it can't be read.</param>
public sealed record DbRoutine(string Schema, string Name, string? Definition);
