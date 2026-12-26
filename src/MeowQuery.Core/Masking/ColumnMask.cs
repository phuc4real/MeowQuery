using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Results;

namespace MeowQuery.Core.Masking;

/// <summary>How one result column is masked (FR-10.3).</summary>
/// <param name="Column">For the audit log: schema.table.column, or the name in the result when the table isn't known.</param>
public sealed record ColumnMask(string Column, MaskingStrategy Strategy, int KeepFirst, int KeepLast, string Salt)
{
    private const string Full = "***";

    /// <summary>A long text would otherwise become as many stars.</summary>
    private const int MaxStars = 20;

    private readonly byte[] _key = Encoding.UTF8.GetBytes(Salt);

    /// <summary>The same masking, whatever column it is for: two columns of a UNION ALL share a mask when this holds, so the join of
    /// their rows keeps it. The record's own equality can't be used: its hidden <see cref="_key"/> is a byte[], compared by reference.</summary>
    public bool SameAs(ColumnMask other) =>
        (Strategy, KeepFirst, KeepLast, Salt) == (other.Strategy, other.KeepFirst, other.KeepLast, other.Salt);

    /// <summary>A NULL stays NULL.</summary>
    /// <param name="type">The database's name for the column's type.</param>
    public string? Apply(object? value, string type) => value is null or DBNull ? null : Strategy switch
    {
        MaskingStrategy.Partial => Partial(Text(value)),
        MaskingStrategy.Email => Email(Text(value)),
        MaskingStrategy.Hash => "h:" + Convert.ToHexStringLower(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(Text(value)))),
        MaskingStrategy.Null => null,
        MaskingStrategy.RedactType => $"<masked:{TypeName(type)}>",
        _ => Full,
    };

    private string Partial(string text)
    {
        // By whole characters, so that none is cut in half.
        var runes = text.EnumerateRunes().ToArray();
        var hidden = (long)runes.Length - KeepFirst - KeepLast;
        if (hidden <= 0) return Full;
        return string.Concat(runes[..KeepFirst]) + new string('*', (int)Math.Min(hidden, MaxStars)) + string.Concat(runes[^KeepLast..]);
    }

    private static string Email(string text)
    {
        var at = text.LastIndexOf('@');
        if (at <= 0) return Full;
        return text.EnumerateRunes().First() + Full + text[at..];
    }

    /// <summary>The value as the result would show it, but whole.</summary>
    private static string Text(object value)
    {
        if (value is string text) return text;
        if (value is byte[] bytes) return Convert.ToHexString(bytes);
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer, Tools.ToolResponse.Options)) CellWriter.Write(json, value);
        using var written = JsonDocument.Parse(buffer.WrittenMemory);
        return written.RootElement.ValueKind == JsonValueKind.String ? written.RootElement.GetString()! : written.RootElement.GetRawText();
    }

    /// <summary>character varying(50) → character varying, master.sys.geography → geography.</summary>
    private static string TypeName(string type)
    {
        var name = type.Split('(')[0].Trim();
        return name[(name.LastIndexOf('.') + 1)..].ToLowerInvariant();
    }
}
