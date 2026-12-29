namespace MeowQuery.Core.Configuration;

public enum DbEngine { SqlServer, PostgreSql, Sqlite }

/// <summary>The Entra modes get their token from Microsoft's library (D-10): from whoever is signed in on this machine, an application
/// with a secret, or the identity of the Azure machine.</summary>
public enum SqlServerAuth { Sql, Integrated, Ntlm, EntraDefault, EntraServicePrincipal, EntraManagedIdentity }

public enum PostgresSslMode { Disable, Require, VerifyCa, VerifyFull }

public enum ToolNameSuffix { Auto, Always, Never }

public enum MaskingStrategy { Full, Partial, Email, Hash, Null, RedactType }

public enum AuditSqlText { RedactLiterals, Full, HashOnly }

public enum AuditRolling { Day, None }

public static class DbEngineNames
{
    /// <summary>The engine as config, tool descriptions and results name it.</summary>
    public static string Name(this DbEngine engine) => engine switch
    {
        DbEngine.SqlServer => "sqlserver",
        DbEngine.PostgreSql => "postgres",
        _ => "sqlite",
    };
}

/// <summary>The whole config, validated. Built only by <see cref="ConfigLoader"/>.</summary>
public sealed class MeowQueryConfig
{
    public required DefaultsConfig Defaults { get; init; }
    public required IReadOnlyList<SourceConfig> Sources { get; init; }
    public required IReadOnlyList<ToolConfig> Tools { get; init; }
    public required ToolNameSuffix ToolNameSuffix { get; init; }
    public required int MaxResponseChars { get; init; }
    public required MaskingConfig Masking { get; init; }
    public required AuditConfig Audit { get; init; }
}

public sealed record DefaultsConfig(int MaxRows, int QueryTimeout, int ConnectionTimeout);

/// <summary>One database. A class, not a record: a record's ToString would print the password.</summary>
public sealed class SourceConfig
{
    public required string Id { get; init; }
    public string? Description { get; init; }
    public required DbEngine Engine { get; init; }

    /// <summary>A raw ADO.NET connection string. When set, the fields below are not, except <see cref="FilePath"/>.</summary>
    public string? ConnectionString { get; init; }

    public string? Host { get; init; }
    public int? Port { get; init; }
    public string? Database { get; init; }
    public string? User { get; init; }
    public string? Password { get; init; }

    public SqlServerAuth Authentication { get; init; }
    public string? Domain { get; init; }
    public bool? Encrypt { get; init; }
    public bool? TrustServerCertificate { get; init; }
    public string? InstanceName { get; init; }
    public bool ReadOnlyIntent { get; init; }

    public PostgresSslMode? SslMode { get; init; }
    public string? SslRootCert { get; init; }
    public string? SearchPath { get; init; }

    /// <summary>SQLite: an absolute path, or <c>:memory:</c>.</summary>
    public string? FilePath { get; init; }

    public int MaxPoolSize { get; init; }

    /// <summary>Null: <see cref="DefaultsConfig.MaxRows"/>.</summary>
    public int? MaxRows { get; init; }

    /// <summary>Where the source points, with no secret.</summary>
    public override string ToString() => Redactor.Describe(this);
}

public sealed record ToolConfig(string Name, string Source, bool ReadOnly, int? MaxRows);

public sealed class MaskingConfig
{
    public bool Enabled { get; init; }

    /// <summary>Refuse SQL that uses a masked column in any other way than to show it (FR-10.5).</summary>
    public bool Strict { get; init; } = true;
    public string? HashSalt { get; init; }
    public bool PiiPreset { get; init; }

    /// <summary>The Vietnamese names of what <see cref="PiiPreset"/> knows in English.</summary>
    public bool PiiViPreset { get; init; }

    public IReadOnlyList<MaskingRule> Rules { get; init; } = [];
    public IReadOnlyList<string> Exclude { get; init; } = [];

    /// <summary>Whether there is anything to mask by, enabled or not.</summary>
    public bool HasRules => PiiPreset || PiiViPreset || Rules.Count > 0;
}

public sealed record MaskingRule(string Match, MaskingStrategy Strategy, int KeepFirst, int KeepLast);

public sealed record AuditConfig(bool Enabled, string Directory, AuditRolling Rolling, int MaxFileSizeMB, int RetainedFileCount, AuditSqlText SqlText);
