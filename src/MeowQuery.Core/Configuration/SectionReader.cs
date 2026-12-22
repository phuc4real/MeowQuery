using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace MeowQuery.Core.Configuration;

/// <summary>Reads one config object: typed values, with <c>${VAR}</c> replaced, and every problem added to one list with its
/// path. A value in a message is the one written in the config, before <c>${VAR}</c> is replaced, so no secret shows.</summary>
internal sealed class SectionReader(IConfiguration section, string path, IReadOnlyDictionary<string, string> env, List<string> errors)
{
    private readonly HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase);

    public string PathOf(string key) => path.Length == 0 ? key : $"{path}.{key}";

    public void Error(string key, string problem) => errors.Add($"{PathOf(key)}: {problem}");

    /// <summary>The value as written, or null when it is absent or empty.</summary>
    public string? Raw(string key)
    {
        _known.Add(key);
        var child = section.GetSection(key);
        if (child.GetChildren().Any())
        {
            Error(key, "must be a single value");
            return null;
        }
        return string.IsNullOrEmpty(child.Value) ? null : child.Value;
    }

    public string? String(string key) => Raw(key) is { } raw ? NullIfEmpty(Interpolation.Expand(raw, env, e => Error(key, e))) : null;

    /// <summary>As <see cref="String"/>, but a setting that is there with no value is an error: an empty "ReadOnly" must not
    /// quietly mean false.</summary>
    public string? Setting(string key)
    {
        var before = errors.Count;
        var value = String(key);
        if (value is null && errors.Count == before && section.GetChildren().Any(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase)))
            Error(key, "is empty. Give it a value or remove it");
        return value;
    }

    public string? Dsn(string key) => Raw(key) is { } raw ? NullIfEmpty(Interpolation.ExpandDsn(raw, env, e => Error(key, e))) : null;

    public int? Int(string key, int min, int max) => Setting(key) is { } text ? ParseInt(key, text, $"'{Raw(key)}'", min, max) : null;

    public bool? Bool(string key) => Setting(key) is { } text ? ParseBool(key, text, $"'{Raw(key)}'") : null;

    public T? Enum<T>(string key, IReadOnlyDictionary<string, T> values) where T : struct =>
        Setting(key) is { } text ? ParseEnum(key, text, $"'{Raw(key)}'", values) : null;

    public int? ParseInt(string key, string text, string shown, int min, int max)
    {
        if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max) return n;
        Error(key, $"{shown} is not a whole number from {min} to {max}");
        return null;
    }

    public bool? ParseBool(string key, string text, string shown)
    {
        if (bool.TryParse(text, out var b)) return b;
        Error(key, $"{shown} is not true or false");
        return null;
    }

    public T? ParseEnum<T>(string key, string text, string shown, IReadOnlyDictionary<string, T> values) where T : struct
    {
        foreach (var (name, value) in values)
            if (string.Equals(name, text, StringComparison.OrdinalIgnoreCase)) return value;
        Error(key, $"{shown} is not one of: {string.Join(", ", values.Keys)}");
        return null;
    }

    public SectionReader Object(string key)
    {
        _known.Add(key);
        var child = section.GetSection(key);
        if (!string.IsNullOrEmpty(child.Value)) Error(key, "must be an object");
        return new SectionReader(child, PathOf(key), env, errors);
    }

    public IReadOnlyList<SectionReader> Objects(string key)
    {
        var list = new List<SectionReader>();
        foreach (var (item, itemPath) in Items(key))
            if (string.IsNullOrEmpty(item.Value)) list.Add(new SectionReader(item, itemPath, env, errors));
            else errors.Add($"{itemPath}: must be an object");
        return list;
    }

    public IReadOnlyList<(string Path, string Value)> Strings(string key)
    {
        var list = new List<(string, string)>();
        foreach (var (item, itemPath) in Items(key))
            if (string.IsNullOrEmpty(item.Value)) errors.Add($"{itemPath}: must be a text value");
            else list.Add((itemPath, Interpolation.Expand(item.Value, env, e => errors.Add($"{itemPath}: {e}"))));
        return list;
    }

    /// <summary>Call last: every key not read above is an error, so a misspelt "ReadOnly" can't pass unseen.</summary>
    public void RejectUnknown()
    {
        foreach (var child in section.GetChildren())
            if (!_known.Contains(child.Key)) Error(child.Key, "unknown setting");
    }

    private List<(IConfigurationSection Item, string Path)> Items(string key)
    {
        _known.Add(key);
        var child = section.GetSection(key);
        var items = child.GetChildren().ToList();
        if (!string.IsNullOrEmpty(child.Value) || items.Any(i => !int.TryParse(i.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
        {
            Error(key, "must be a list");
            return [];
        }
        return items.Select((item, index) => (item, $"{PathOf(key)}[{index}]")).ToList();
    }

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
}
