using System.Buffers;
using System.Collections;
using System.Data.Common;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using MeowQuery.Core.Tools;

namespace MeowQuery.Core.Results;

/// <summary>One database value as JSON (FR-4.4).</summary>
internal static class CellWriter
{
    public const int MaxChars = 4_000;
    private const long MaxExactInteger = 1L << 53;

    /// <summary>The value, or the driver's own text when .NET has no type for it, such as a decimal of 38 digits. One value that
    /// can't be read doesn't fail the query; the connectors read the types they know better (M1.3, M1.4).</summary>
    public static object? Read(DbDataReader reader, int ordinal)
    {
        try { return reader.GetValue(ordinal); }
        catch (Exception e) when (IsUnreadable(e))
        {
            try { return reader.GetProviderSpecificValue(ordinal).ToString(); }
            catch (Exception again) when (IsUnreadable(again)) { return $"<unreadable: {reader.GetDataTypeName(ordinal)}>"; }
        }
    }

    /// <summary>A missing type assembly (hierarchyid, geography) shows as a file error. Real I/O errors are not caught.</summary>
    private static bool IsUnreadable(Exception e) =>
        e is OverflowException or InvalidCastException or ArgumentOutOfRangeException or FormatException or NotSupportedException or FileNotFoundException or TypeLoadException;

    public static void Write(Utf8JsonWriter json, object? value)
    {
        switch (value)
        {
            case null or DBNull: json.WriteNullValue(); break;
            case bool v: json.WriteBooleanValue(v); break;
            case byte or sbyte or short or ushort or int or uint: json.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture)); break;
            // Past 2^53 most JSON readers round, so the exact digits go as text.
            case long v when v is >= -MaxExactInteger and <= MaxExactInteger: json.WriteNumberValue(v); break;
            case ulong v when v <= MaxExactInteger: json.WriteNumberValue(v); break;
            case long or ulong or BigInteger: json.WriteStringValue(((IFormattable)value).ToString(null, CultureInfo.InvariantCulture)); break;
            case decimal v when IsExact(v): json.WriteNumberValue(v); break;
            case decimal v: json.WriteStringValue(v.ToString(CultureInfo.InvariantCulture)); break;
            case double v when double.IsFinite(v): json.WriteNumberValue(v); break;
            case float v when float.IsFinite(v): json.WriteNumberValue(v); break;
            case double or float: json.WriteStringValue(((IFormattable)value).ToString(null, CultureInfo.InvariantCulture)); break;
            case DateTime v: json.WriteStringValue(v.ToString(v.Kind == DateTimeKind.Utc ? "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'" : "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)); break;
            case DateTimeOffset v: json.WriteStringValue(v.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture)); break;
            case DateOnly v: json.WriteStringValue(v.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)); break;
            case TimeOnly v: json.WriteStringValue(v.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)); break;
            case TimeSpan v: json.WriteStringValue(v.ToString("c", CultureInfo.InvariantCulture)); break;
            case byte[] v: json.WriteStringValue($"<binary:{v.Length} bytes>"); break;
            case string v: json.WriteStringValue(Shorten(v)); break;
            case char v: json.WriteStringValue(v.ToString()); break;
            case BitArray v: json.WriteStringValue(Shorten(string.Concat(v.Cast<bool>().Select(b => b ? '1' : '0')))); break;
            case Array v: WriteArray(json, v); break;
            default: json.WriteStringValue(Shorten(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "")); break;
        }
    }

    public static string Shorten(string text, int max = MaxChars)
    {
        if (text.Length <= max) return text;
        var keep = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return $"{text.AsSpan(0, keep)}…[truncated {text.Length - keep} chars]";
    }

    /// <summary>A PostgreSQL array. Over the cell cap it becomes its own JSON text, shortened.</summary>
    private static void WriteArray(Utf8JsonWriter json, Array array)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var inner = new Utf8JsonWriter(buffer, ToolResponse.Options))
        {
            WriteDimension(inner, array, new int[array.Rank], 0);
        }
        var text = Encoding.UTF8.GetString(buffer.WrittenSpan);
        if (text.Length <= MaxChars) json.WriteRawValue(text);
        else json.WriteStringValue(Shorten(text));
    }

    private static void WriteDimension(Utf8JsonWriter json, Array array, int[] index, int dimension)
    {
        json.WriteStartArray();
        for (var i = array.GetLowerBound(dimension); i <= array.GetUpperBound(dimension); i++)
        {
            index[dimension] = i;
            if (dimension + 1 < array.Rank) WriteDimension(json, array, index, dimension + 1);
            else Write(json, array.GetValue(index));
        }
        json.WriteEndArray();
    }

    private static bool IsExact(decimal value)
    {
        var asDouble = (double)value;
        return Math.Abs(asDouble) < 7e27 && (decimal)asDouble == value && value == decimal.Parse(asDouble.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);
    }
}
