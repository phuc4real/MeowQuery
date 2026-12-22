using System.Data.Common;
using System.Text;

namespace MeowQuery.Core.Configuration;

/// <summary>The one place that turns connection settings into text that may be shown or logged.</summary>
public sealed class Redactor
{
    public const string Mask = "***";
    private static readonly string[] SecretWords = ["password", "pwd", "psw", "passphrase", "token", "secret"];

    /// <summary>The connection string keys whose values are shown. Drivers have many names for a password, so the rest is masked.</summary>
    private static readonly string[] ShownKeys =
    [
        "host", "server", "data source", "datasource", "address", "addr", "network address", "port", "database", "db", "initial catalog",
        "user id", "userid", "user name", "username", "user", "uid", "encrypt", "trust server certificate", "trustservercertificate",
        "ssl mode", "sslmode", "integrated security", "trusted_connection",
    ];

    private readonly string[] _secrets;

    public Redactor(IEnumerable<SourceConfig> sources) =>
        _secrets = sources.SelectMany(SecretsOf).Where(s => s.Length > 0)
            .SelectMany(s => new[] { s, Uri.EscapeDataString(s) })
            .Distinct().OrderByDescending(s => s.Length).ToArray();

    /// <summary>Replaces every configured password in a text MeowQuery didn't write, such as a driver's error message.</summary>
    public string Redact(string text) => _secrets.Aggregate(text, (t, s) => t.Replace(s, Mask, StringComparison.Ordinal));

    /// <summary>A source as a DSN (or its connection string) with the password replaced.</summary>
    public static string Describe(SourceConfig source)
    {
        if (source.ConnectionString is { } raw) return ConnectionString(raw);
        if (source.Engine == DbEngine.Sqlite) return $"sqlite:///{source.FilePath}";
        var text = new StringBuilder(source.Engine.Name()).Append("://");
        if (source.User is { } user)
        {
            text.Append(Uri.EscapeDataString(user));
            if (source.Password is not null) text.Append(':').Append(Mask);
            text.Append('@');
        }
        text.Append(source.Host is { } h && h.Contains(':') ? $"[{h}]" : source.Host);
        if (source.Port is { } port) text.Append(':').Append(port);
        if (source.Database is { } database) text.Append('/').Append(database);
        if (source.InstanceName is { } instance) text.Append("?instanceName=").Append(instance);
        return text.ToString();
    }

    public static string ConnectionString(string raw)
    {
        try
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = raw };
            foreach (var key in builder.Keys.Cast<string>().ToList())
                if (!ShownKeys.Contains(key.Trim(), StringComparer.OrdinalIgnoreCase)) builder[key] = Mask;
            return builder.ConnectionString;
        }
        catch (ArgumentException)
        {
            return Mask;
        }
    }

    private static bool IsSecret(string key) => SecretWords.Any(w => key.Contains(w, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> SecretsOf(SourceConfig source)
    {
        if (source.Password is { } password) yield return password;
        if (source.ConnectionString is not { } raw) yield break;
        // The loader has already refused a connection string that doesn't parse.
        var builder = new DbConnectionStringBuilder { ConnectionString = raw };
        foreach (string key in builder.Keys)
            if (IsSecret(key) && builder[key] is string value) yield return value;
    }
}
