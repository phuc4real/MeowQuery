using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;
using Npgsql.PostgresTypes;

namespace MeowQuery.Connectors.PostgreSql;

/// <param name="Name">The type's name, or its element's for an array. For a domain, that of the type under it.</param>
internal readonly record struct CellType(string Name, bool IsArray, char Delimiter);

/// <summary>Turns the server's text for a value into what <see cref="Core.Results.CellWriter"/> writes. A text that is not as
/// expected (infinity, a date before Christ, another DateStyle) stays as the server wrote it.</summary>
internal static partial class PostgresCells
{
    /// <summary>A reader for the columns of the current result set, which must come as text.</summary>
    /// <param name="userTypes">By id, the types that are not built in. One that is missing stays as text.</param>
    public static Func<int, object?> For(NpgsqlDataReader reader, IReadOnlyDictionary<uint, CellType> userTypes)
    {
        var columns = Enumerable.Range(0, reader.FieldCount)
            .Select(i => Converter(userTypes.TryGetValue(reader.GetDataTypeOID(i), out var type) ? type : BuiltIn(reader.GetPostgresType(i)))).ToArray();
        return i => reader.IsDBNull(i) ? null : columns[i](reader.GetString(i));
    }

    private static CellType BuiltIn(PostgresType type) => type is PostgresArrayType { Element.InternalName: var element }
        ? new CellType(element, true, element == "box" ? ';' : ',')
        : new CellType(type.InternalName, false, ',');

    private static Func<string, object?> Converter(CellType type)
    {
        if (type.IsArray)
        {
            var convert = Converter(type with { IsArray = false });
            return text => ArrayOf(text, type.Delimiter, convert);
        }
        return type.Name switch
        {
            "int2" or "int4" or "int8" or "oid" => static t => long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : t,
            "bool" => static t => t == "t",
            "float4" => static t => float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : t,
            "float8" => static t => double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : t,
            // Past 28 digits a .NET decimal rounds.
            "numeric" => static t => decimal.TryParse(t, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) && v.ToString(CultureInfo.InvariantCulture) == t ? v : t,
            "bytea" => static t => t.StartsWith(@"\x", StringComparison.Ordinal) ? $"<binary:{(t.Length - 2) / 2} bytes>" : "<binary>",
            "timestamp" or "timestamptz" => static t => Timestamp().Match(t) is { Success: true } m ? $"{m.Groups[1]}T{m.Groups[2]}{Offset(m.Groups[3].Value)}" : t,
            _ => static t => t,
        };
    }

    /// <summary>The server leaves out the minutes of a whole hour: +07.</summary>
    private static string Offset(string offset) => offset.Length == 3 ? offset + ":00" : offset;

    [GeneratedRegex(@"\A(\d{4}-\d\d-\d\d) (\d\d:\d\d:\d\d(?:\.\d+)?)([+-]\d\d(?::\d\d)?)?\z")]
    private static partial Regex Timestamp();

    /// <summary>{1,NULL,"a \"b\""}, with the bounds [2:4]= in front when they don't start at 1.</summary>
    private static object ArrayOf(string text, char delimiter, Func<string, object?> convert)
    {
        var at = text.IndexOf('{');
        return at < 0 ? text : Level();

        object?[] Level()
        {
            var items = new List<object?>();
            at++;
            while (text[at] != '}')
            {
                if (text[at] == delimiter) at++;
                items.Add(text[at] == '{' ? Level() : Item());
            }
            at++;
            return [.. items];
        }

        object? Item()
        {
            var item = new StringBuilder();
            var quoted = text[at] == '"';
            if (quoted) at++;
            while (quoted ? text[at] != '"' : text[at] != delimiter && text[at] != '}')
            {
                if (text[at] == '\\') at++;
                item.Append(text[at++]);
            }
            if (quoted) at++;
            return !quoted && item.ToString() == "NULL" ? null : convert(item.ToString());
        }
    }
}
