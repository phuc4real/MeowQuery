using MeowQuery.Core.Results;
using Microsoft.Data.SqlClient;

namespace MeowQuery.Connectors.SqlServer;

/// <summary>Reads the types that <c>GetValue</c> loses something of, or can't read.</summary>
internal static class SqlServerCells
{
    /// <summary>A reader for the columns of the current result set.</summary>
    public static Func<int, object?> For(SqlDataReader reader)
    {
        var columns = Enumerable.Range(0, reader.FieldCount).Select(i => Column(reader.GetDataTypeName(i))).ToArray();
        return i => reader.IsDBNull(i) ? null : columns[i](reader, i);
    }

    private static Func<SqlDataReader, int, object?> Column(string type)
    {
        // A CLR type is named with its database and schema: master.sys.geography.
        var name = type[(type.LastIndexOf('.') + 1)..].ToLowerInvariant();
        return name switch
        {
            "date" => static (r, i) => r.GetFieldValue<DateOnly>(i),
            "hierarchyid" or "geography" or "geometry" => (r, i) => $"<{name}: {r.GetBytes(i, 0, null, 0, 0)} bytes; select its .ToString() for text>",
            _ => CellWriter.Read,
        };
    }
}
