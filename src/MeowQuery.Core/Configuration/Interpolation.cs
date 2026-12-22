using System.Text.RegularExpressions;

namespace MeowQuery.Core.Configuration;

/// <summary><c>${VAR}</c> and <c>${VAR:-default}</c> (FR-5.3). As in a shell, the default also replaces an empty value.</summary>
internal static partial class Interpolation
{
    public static string Expand(string template, IReadOnlyDictionary<string, string> env, Action<string> error) =>
        Expand(template, env, error, static (_, value) => value);

    /// <summary>A DSN: a variable inside the user or password part is taken as it is, whatever characters it has. A DSN
    /// that is one variable as a whole is an ordinary DSN, percent-encoded by whoever set it.</summary>
    public static string ExpandDsn(string template, IReadOnlyDictionary<string, string> env, Action<string> error)
    {
        // Positions are kept, so a '/' or '@' inside ${VAR:-default} doesn't count.
        var shape = Variable().Replace(template, m => new string('x', m.Length));
        var start = shape.IndexOf("://", StringComparison.Ordinal);
        var userInfoEnd = -1;
        if (start >= 0)
        {
            start += 3;
            var end = shape.IndexOfAny(['/', '?', '#'], start);
            var authority = end < 0 ? shape[start..] : shape[start..end];
            var at = authority.LastIndexOf('@');
            if (at >= 0) userInfoEnd = start + at;
        }
        return Expand(template, env, error, (index, value) => index >= start && index < userInfoEnd ? Uri.EscapeDataString(value) : value);
    }

    private static string Expand(string template, IReadOnlyDictionary<string, string> env, Action<string> error, Func<int, string, string> encode)
    {
        if (!template.Contains("${", StringComparison.Ordinal)) return template;
        if (Variable().Replace(template, "").Contains("${", StringComparison.Ordinal))
            error("has a malformed ${...}. Use ${VAR} or ${VAR:-default}");
        return Variable().Replace(template, m =>
        {
            var name = m.Groups["name"].Value;
            var fallback = m.Groups["default"];
            env.TryGetValue(name, out var value);
            if (string.IsNullOrEmpty(value) && fallback.Success) value = fallback.Value;
            if (value is not null) return encode(m.Index, value);
            error($"environment variable '{name}' is not set");
            return "";
        });
    }

    [GeneratedRegex(@"\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)(?::-(?<default>[^}]*))?\}")]
    private static partial Regex Variable();
}
