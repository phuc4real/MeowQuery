using System.Data.Common;
using System.Text.RegularExpressions;

namespace MeowQuery.Core.Configuration;

/// <summary>Reads one entry of <c>Sources</c> in its three forms: a DSN, a raw connection string, or fields (FR-1.1).</summary>
internal sealed partial class SourceReader(bool isWindows, string baseDirectory, List<string> warnings)
{
    private static readonly string[] CommonFields = ["Host", "Port", "Database", "User", "Password"];
    private static readonly string[] SqlServerFields = ["Authentication", "Domain", "Encrypt", "TrustServerCertificate", "InstanceName", "ApplicationIntent"];
    private static readonly string[] PostgresFields = ["SslMode", "SslRootCert", "SearchPath"];
    private static readonly string[] SqliteFields = ["Path"];
    private static readonly string[] AllFields = [.. CommonFields, .. SqlServerFields, .. PostgresFields, .. SqliteFields];

    private static readonly Dictionary<string, DbEngine> Engines = new()
    {
        ["sqlserver"] = DbEngine.SqlServer, ["postgres"] = DbEngine.PostgreSql, ["postgresql"] = DbEngine.PostgreSql, ["sqlite"] = DbEngine.Sqlite,
    };

    private static readonly Dictionary<string, SqlServerAuth> Auths = new()
    {
        ["sql"] = SqlServerAuth.Sql, ["integrated"] = SqlServerAuth.Integrated, ["ntlm"] = SqlServerAuth.Ntlm,
        ["entra-default"] = SqlServerAuth.EntraDefault, ["entra-service-principal"] = SqlServerAuth.EntraServicePrincipal, ["entra-managed-identity"] = SqlServerAuth.EntraManagedIdentity,
    };

    private static readonly Dictionary<string, PostgresSslMode> SslModes = new()
    {
        ["disable"] = PostgresSslMode.Disable, ["require"] = PostgresSslMode.Require,
        ["verify-ca"] = PostgresSslMode.VerifyCa, ["verify-full"] = PostgresSslMode.VerifyFull,
    };

    private static readonly Dictionary<string, bool> Intents = new() { ["ReadWrite"] = false, ["ReadOnly"] = true };

    public static bool IsValidId(string id) => id.Length <= 24 && IdPattern().IsMatch(id);

    /// <param name="Shown">How a message may show the value.</param>
    private sealed record Field(string Value, string Shown);

    public SourceConfig? Read(SectionReader r, string id)
    {
        var description = r.String("Description");
        var maxRows = r.Int("MaxRows", 0, int.MaxValue - 1);
        var pool = r.Int("MaxPoolSize", 1, 1_000) ?? 10;
        var engine = r.Enum("Type", Engines);
        var dsn = r.Dsn("Dsn");
        var raw = r.String("ConnectionString");

        var fields = new Dictionary<string, Field>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in AllFields)
            if ((name == "Password" ? r.String(name) : r.Setting(name)) is { } value)
                fields[name] = new Field(value, name == "Password" ? Redactor.Mask : $"'{r.Raw(name)}'");

        if (raw is not null) return ReadConnectionString();
        if (r.Raw("ConnectionString") is not null) return null;

        // With a variable in it, or without the '@' that shows where the password ends, no part of a DSN is shown.
        var dsnIsPlain = r.Raw("Dsn") is { } written && !written.Contains("${", StringComparison.Ordinal) && written.Contains('@');

        if (dsn is not null)
        {
            if (DsnParser.Parse(dsn, e => r.Error("Dsn", e)) is not { } parsed) return null;
            if (engine is not null && engine != parsed.Engine)
                r.Error("Type", $"'{engine.Value.Name()}' and the Dsn's '{parsed.Engine.Name()}' disagree");
            engine = parsed.Engine;
            foreach (var (name, value) in parsed.Fields) MergeDsnField(name, value);
        }
        else if (r.Raw("Dsn") is not null) return null;

        if (engine is null)
        {
            if (r.Raw("Type") is null) r.Error("Type", "is required without a Dsn. Give a Dsn, a ConnectionString with Type, or Type with Host and the other fields");
            return null;
        }

        string[] allowed = engine switch
        {
            DbEngine.SqlServer => [.. CommonFields, .. SqlServerFields],
            DbEngine.PostgreSql => [.. CommonFields, .. PostgresFields],
            _ => SqliteFields,
        };
        foreach (var name in fields.Keys.Where(f => !allowed.Contains(f, StringComparer.OrdinalIgnoreCase)))
            r.Error(name, $"is not a setting of {engine.Value.Name()} sources");

        return engine == DbEngine.Sqlite ? ReadSqlite() : ReadServer();

        string? Text(string name) => fields.GetValueOrDefault(name)?.Value;

        T? Parse<T>(string name, Func<string, string, string, T?> parse) where T : struct =>
            fields.TryGetValue(name, out var f) ? parse(name, f.Value, f.Shown) : null;

        bool? Flag(string name) => Parse(name, r.ParseBool);

        void MergeDsnField(string name, string value)
        {
            // A DSN value is never shown when it is wrong: it may be a piece of a password that was not percent-encoded.
            if (!fields.TryGetValue(name, out var field)) fields[name] = new Field(value, "the Dsn's value");
            else if (!string.Equals(field.Value, value, name is "Password" or "User" or "Database" ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                r.Error(name, $"{field.Shown} and the Dsn's {(name == "Password" ? Redactor.Mask : dsnIsPlain ? $"'{value}'" : "value")} disagree");
        }

        SourceConfig? ReadConnectionString()
        {
            if (dsn is not null || fields.Count > 0)
                r.Error("ConnectionString", "cannot be combined with Dsn or connection fields. Only Type goes with it");
            if (engine is null && r.Raw("Type") is null) r.Error("Type", "is required with ConnectionString");
            string? file = null;
            try
            {
                var builder = new DbConnectionStringBuilder { ConnectionString = raw };
                if (engine == DbEngine.Sqlite)
                    file = new[] { "Data Source", "DataSource", "Filename" }.Select(k => builder.TryGetValue(k, out var v) ? v as string : null).FirstOrDefault(v => !string.IsNullOrEmpty(v));
            }
            catch (ArgumentException)
            {
                r.Error("ConnectionString", "is not a valid connection string (its text is not shown, it may hold a password)");
                return null;
            }
            if (engine == DbEngine.Sqlite && (file is null || file.StartsWith("file:", StringComparison.OrdinalIgnoreCase)))
            {
                r.Error("ConnectionString", "needs a Data Source with the path of the file, not a file: URI");
                return null;
            }
            return engine is null ? null : new SourceConfig
            {
                Id = id, Description = description, Engine = engine.Value, ConnectionString = raw, MaxPoolSize = pool, MaxRows = maxRows, FilePath = FullPath(file),
            };
        }

        SourceConfig? ReadSqlite()
        {
            if (Text("Path") is not { } file)
            {
                r.Error("Path", "is required");
                return null;
            }
            return new SourceConfig
            {
                Id = id, Description = description, Engine = DbEngine.Sqlite, MaxPoolSize = pool, MaxRows = maxRows,
                FilePath = FullPath(file),
            };
        }

        string? FullPath(string? file) => file is null or ":memory:" ? file : Path.GetFullPath(file, baseDirectory);

        SourceConfig ReadServer()
        {
            if (Text("Host") is null) r.Error("Host", "is required");
            var user = Text("User");
            var domain = Text("Domain");
            var auth = Parse<SqlServerAuth>("Authentication", (k, v, s) => r.ParseEnum(k, v, s, Auths)) ?? SqlServerAuth.Sql;
            var encrypt = Flag("Encrypt");
            if (engine == DbEngine.PostgreSql) Require("User", user);
            else if (auth == SqlServerAuth.Sql)
            {
                Require("User", user);
                Require("Password", Text("Password"));
                if (domain is not null) r.Error("Domain", "is only for Authentication 'ntlm'");
            }
            else if (auth == SqlServerAuth.Integrated)
            {
                if (user is not null || fields.ContainsKey("Password") || domain is not null)
                    r.Error("Authentication", "'integrated' connects as the current Windows user. Remove User, Password and Domain, or use 'ntlm'");
            }
            else if (auth is SqlServerAuth.EntraDefault or SqlServerAuth.EntraServicePrincipal or SqlServerAuth.EntraManagedIdentity)
            {
                if (domain is not null) r.Error("Domain", "is only for Authentication 'ntlm'");
                if (auth == SqlServerAuth.EntraServicePrincipal)
                {
                    // The application's id and its secret.
                    Require("User", user);
                    Require("Password", Text("Password"));
                }
                else if (fields.ContainsKey("Password")) r.Error("Password", "is not used by this Authentication. For an application with a secret use 'entra-service-principal'");
                // Who reads the token can use it.
                if (encrypt == false) r.Error("Encrypt", "must be on for the Entra modes, because the login sends a token");
            }
            else
            {
                if (user?.IndexOf('\\') is { } slash and >= 0)
                {
                    var inUser = user[..slash];
                    if (domain is not null && !string.Equals(domain, inUser, StringComparison.OrdinalIgnoreCase))
                        r.Error("Domain", $"{fields["Domain"].Shown} and the domain in User disagree");
                    domain ??= inUser;
                    user = user[(slash + 1)..];
                }
                if (!isWindows) r.Error("Authentication", "`ntlm` is supported on Windows only; use `integrated` (Kerberos) or `sql`.");
                Require("Domain", domain);
                Require("User", user);
                Require("Password", Text("Password"));
                if (encrypt == false) warnings.Add($"{r.PathOf("Encrypt")}: 'ntlm' without encryption. Turn Encrypt on");
            }
            var rootCert = Text("SslRootCert");
            return new SourceConfig
            {
                Id = id, Description = description, Engine = engine.Value, MaxPoolSize = pool, MaxRows = maxRows,
                Host = Text("Host"), Database = Text("Database"), User = user, Password = Text("Password"),
                Port = Parse<int>("Port", (k, v, s) => r.ParseInt(k, v, s, 1, 65_535)),
                Authentication = auth, Domain = domain, Encrypt = encrypt, TrustServerCertificate = Flag("TrustServerCertificate"),
                InstanceName = Text("InstanceName"),
                ReadOnlyIntent = Parse<bool>("ApplicationIntent", (k, v, s) => r.ParseEnum(k, v, s, Intents)) ?? false,
                SslMode = Parse<PostgresSslMode>("SslMode", (k, v, s) => r.ParseEnum(k, v, s, SslModes)),
                SslRootCert = rootCert is null ? null : Path.GetFullPath(rootCert, baseDirectory),
                SearchPath = Text("SearchPath"),
            };
        }

        void Require(string name, string? value)
        {
            if (string.IsNullOrEmpty(value)) r.Error(name, "is required");
        }
    }

    [GeneratedRegex(@"\A[a-z0-9]+(?:[-_][a-z0-9]+)*\z")]
    private static partial Regex IdPattern();
}
