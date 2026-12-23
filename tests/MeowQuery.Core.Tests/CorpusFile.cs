using System.Globalization;
using System.Text.RegularExpressions;

namespace MeowQuery.Tests;

/// <summary>Reads tests/corpus/&lt;engine&gt;.txt; its README has the format.</summary>
internal static partial class CorpusFile
{
    public static IEnumerable<(bool Allowed, string Line)> Read(string engine)
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "MeowQuery.slnx"))) root = Path.GetDirectoryName(root)!;
        return File.ReadLines(Path.Combine(root, "tests", "corpus", engine + ".txt")).Where(l => l.Length > 2 && l[0] is '+' or '-').Select(l => (l[0] == '+', l[2..]));
    }

    /// <summary>The strict masking corpus: '-' is refused, '*' shows masked values only, '+' has nothing to mask.</summary>
    public static IEnumerable<(char Mark, string Text)> ReadMasking(string engine)
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "MeowQuery.slnx"))) root = Path.GetDirectoryName(root)!;
        return File.ReadLines(Path.Combine(root, "tests", "corpus", $"masking-{engine}.txt")).Where(l => l.Length > 2 && l[0] is '+' or '-' or '*').Select(l => (l[0], l[2..]));
    }

    public static string Unescape(string text) => Escape().Replace(text, m => m.Value[1] switch
    {
        'n' => "\n", 'r' => "\r", 't' => "\t", '0' => "\0", '\\' => "\\",
        _ => ((char)int.Parse(m.Value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString(),
    });

    [GeneratedRegex(@"\\(n|r|t|0|\\|u[0-9A-Fa-f]{4})")]
    private static partial Regex Escape();
}
