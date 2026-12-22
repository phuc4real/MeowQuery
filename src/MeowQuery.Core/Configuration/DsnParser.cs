namespace MeowQuery.Core.Configuration;

/// <summary>Splits a DSN (FR-1.2) into the same field names the config file uses. Its errors never repeat a part of the DSN:
/// with a character that should have been percent-encoded, any part may hold a piece of the password.</summary>
internal static class DsnParser
{
    private static readonly Dictionary<string, string> SqlServerParams = new(StringComparer.OrdinalIgnoreCase)
    {
        ["authentication"] = "Authentication", ["domain"] = "Domain", ["encrypt"] = "Encrypt",
        ["trustServerCertificate"] = "TrustServerCertificate", ["instanceName"] = "InstanceName", ["applicationIntent"] = "ApplicationIntent",
    };

    private static readonly Dictionary<string, string> PostgresParams = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sslmode"] = "SslMode", ["sslrootcert"] = "SslRootCert", ["search_path"] = "SearchPath",
    };

    public static (DbEngine Engine, Dictionary<string, string> Fields)? Parse(string dsn, Action<string> error)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var colon = dsn.IndexOf("://", StringComparison.Ordinal);
        DbEngine? engine = colon < 0 ? null : dsn[..colon].ToLowerInvariant() switch
        {
            "sqlserver" => DbEngine.SqlServer,
            "postgres" or "postgresql" => DbEngine.PostgreSql,
            "sqlite" => DbEngine.Sqlite,
            _ => null,
        };
        if (engine is null)
        {
            error("must start with sqlserver://, postgres://, postgresql:// or sqlite:///");
            return null;
        }
        var rest = dsn[(colon + 3)..];

        if (engine == DbEngine.Sqlite)
        {
            if (rest.Length < 2 || rest[0] != '/' || rest.Contains('?'))
            {
                error("must look like sqlite:///path/to/file.db or sqlite:///:memory:");
                return null;
            }
            fields["Path"] = Uri.UnescapeDataString(rest[1..]);
            return (engine.Value, fields);
        }

        var end = rest.IndexOfAny(['/', '?', '#']);
        var authority = end < 0 ? rest : rest[..end];
        var tail = end < 0 ? "" : rest[end..];
        if (tail.Contains('@') || tail.Contains('#') || authority.Count(c => c == '@') > 1)
        {
            error("has a special character in the wrong place. Percent-encode special characters in the user and password (@ is %40, / is %2F, # is %23, ? is %3F)");
            return null;
        }

        var at = authority.IndexOf('@');
        if (at >= 0)
        {
            var user = authority[..at];
            var split = user.IndexOf(':');
            Set("User", split < 0 ? user : user[..split]);
            if (fields.TryGetValue("User", out var name) && name.Contains(':'))
            {
                error("has a ':' inside the user name. Use one variable for the user and another for the password: ${USER}:${PASSWORD}");
                return null;
            }
            if (split >= 0) Set("Password", user[(split + 1)..]);
        }

        var host = authority[(at + 1)..];
        var portAt = host.StartsWith('[') ? host.IndexOf("]:", StringComparison.Ordinal) + 1 : host.IndexOf(':');
        // ":5432" is a port without a host; "::1" is an address.
        if (portAt > 0 || (portAt == 0 && host.LastIndexOf(':') == 0 && !host.StartsWith('[')))
        {
            Set("Port", host[(portAt + 1)..]);
            host = host[..portAt];
        }
        Set("Host", host.Trim('[', ']'));

        var query = tail.IndexOf('?');
        var path = query < 0 ? tail : tail[..query];
        if (path.Length > 1) Set("Database", path[1..]);
        if (query < 0) return (engine.Value, fields);

        var known = engine == DbEngine.SqlServer ? SqlServerParams : PostgresParams;
        foreach (var pair in tail[(query + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0 || !known.TryGetValue(pair[..eq], out var field))
                error($"has an unknown parameter. {engine.Value.Name()} takes: {string.Join(", ", known.Keys)}");
            else if (!fields.TryAdd(field, Uri.UnescapeDataString(pair[(eq + 1)..])))
                error($"has the parameter '{pair[..eq]}' twice");
        }
        return (engine.Value, fields);

        void Set(string name, string value)
        {
            if (value.Length > 0) fields[name] = Uri.UnescapeDataString(value);
        }
    }
}
