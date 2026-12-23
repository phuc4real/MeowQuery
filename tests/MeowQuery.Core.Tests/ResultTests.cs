using System.Data;
using System.Data.Common;
using System.Text.Json;
using MeowQuery.Core.Configuration;
using MeowQuery.Core.Results;
using MeowQuery.Core.Tools;

namespace MeowQuery.Core.Tests;

public sealed class ResultTests
{
    private const int Cap = 80_000;

    private static DbDataReader Rows(string[] columns, IEnumerable<object?[]> rows)
    {
        var table = new DataTable();
        // DataTable refuses repeated names, so the wrapper gives them.
        for (var i = 0; i < columns.Length; i++) table.Columns.Add($"c{i}", typeof(object));
        foreach (var row in rows) table.Rows.Add(row.Select(v => v ?? DBNull.Value).ToArray());
        return new NamedReader(table.CreateDataReader(), columns);
    }

    private static async Task<(JsonElement Statement, bool Unread, string Json)> One(string[] columns, IEnumerable<object?[]> rows, int maxRows = 400, int cap = Cap)
    {
        var formatter = new ResultFormatter("dev", maxRows, cap, null);
        var unread = await formatter.AddRowsAsync("SELECT 1", Rows(columns, rows), default);
        var json = formatter.Complete().Json;
        Assert.True(json.Length <= cap, $"{json.Length} characters");
        return (JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty("statements")[0], unread, json);
    }

    private static async Task<string> Cell(object? value) => (await One(["c"], [[value]])).Statement.GetProperty("rows")[0][0].GetRawText();

    [Fact]
    public async Task The_envelope_is_the_one_of_the_PRD()
    {
        var formatter = new ResultFormatter("dev_sql", 400, Cap, null);
        Assert.False(await formatter.AddRowsAsync("SELECT Id, Email FROM t", Rows(["Id", "Email"], [[1, "é \"a\""], [2, null]]), default));
        formatter.AddAffected("DELETE t", 3);
        formatter.AddAffected("DROP TABLE t", null);
        formatter.AddMessage("hello");
        Assert.Equal(
            """{"success":true,"data":{"source_id":"dev_sql","statements":[{"sql":"SELECT Id, Email FROM t","columns":["Id","Email"],"rows":[[1,"é \"a\""],[2,null]],"count":2,"truncated":false},{"sql":"DELETE t","columns":[],"rows":[],"count":3,"truncated":false},{"sql":"DROP TABLE t","columns":[],"rows":[],"count":null,"truncated":false}],"messages":["hello"]}}""",
            formatter.Complete().Json);
    }

    [Theory]
    [InlineData(1000, 400, 400, true)]
    [InlineData(401, 400, 400, true)]
    [InlineData(400, 400, 400, false)]
    [InlineData(0, 400, 0, false)]
    [InlineData(1000, 0, 1000, false)]
    public async Task Rows_stop_at_the_limit(int available, int limit, int expected, bool truncated)
    {
        var (statement, unread, _) = await One(["n"], Enumerable.Range(0, available).Select(i => new object?[] { i }), limit);
        Assert.Equal((expected, expected, truncated, truncated),
            (statement.GetProperty("rows").GetArrayLength(), statement.GetProperty("count").GetInt32(), statement.GetProperty("truncated").GetBoolean(), unread));
        Assert.Equal(truncated ? "max_rows" : null, statement.TryGetProperty("truncated_reason", out var r) ? r.GetString() : null);
    }

    [Theory]
    [InlineData(400, 50, 20, Cap)]
    [InlineData(1, 60, 4000, Cap)]
    [InlineData(400, 3, 300, 1000)]
    [InlineData(5, 200, 1, 1000)]
    public async Task A_big_result_is_cut_between_rows(int rows, int columns, int width, int cap)
    {
        var names = Enumerable.Range(0, columns).Select(i => $"column_name_{i}").ToArray();
        var (statement, unread, _) = await One(names, Enumerable.Range(0, rows).Select(_ => names.Select(_ => (object?)new string('é', width)).ToArray()), cap: cap);
        Assert.True(unread);
        Assert.Equal("size", statement.GetProperty("truncated_reason").GetString());
        Assert.True(statement.GetProperty("rows").GetArrayLength() < rows);
    }

    [Fact]
    public async Task Many_statements_and_messages_stay_under_the_cap()
    {
        var formatter = new ResultFormatter("dev", 400, 1000, null);
        for (var i = 0; i < 200; i++)
        {
            await formatter.AddRowsAsync(new string('x', 5000), Rows(["a"], [["value"]]), default);
            formatter.AddMessage(new string('m', 90));
        }
        var json = formatter.Complete().Json;
        Assert.True(json.Length <= 1000, $"{json.Length}");
        var data = JsonDocument.Parse(json).RootElement.GetProperty("data");
        Assert.Equal(200, data.GetProperty("statements").GetArrayLength() + data.GetProperty("statements_left_out").GetInt32());
        Assert.Equal(200, data.GetProperty("messages").GetArrayLength() + data.GetProperty("messages_left_out").GetInt32());
    }

    [Fact]
    public async Task A_message_between_the_rows_does_not_cost_the_result_set()
    {
        var formatter = new ResultFormatter("dev", 0, 10_000, null);
        IEnumerable<object?[]> Source()
        {
            for (var i = 0; i < 1000; i++) yield return [new string('x', 40)];
        }
        var reader = new NamedReader(new DataTable().CreateDataReader(), ["c"], Source().GetEnumerator(), row => { if (row == 150) formatter.AddMessage(new string('m', 2000)); });
        Assert.True(await formatter.AddRowsAsync("SELECT 1", reader, default));
        var json = formatter.Complete().Json;
        Assert.True(json.Length <= 10_000);
        var data = JsonDocument.Parse(json).RootElement.GetProperty("data");
        Assert.True(data.GetProperty("statements")[0].GetProperty("count").GetInt32() >= 150);
        Assert.Equal(1, data.GetProperty("messages").GetArrayLength());
    }

    [Fact]
    public async Task Repeated_and_empty_names_become_unique()
    {
        var columns = (await One(["id", "id", "id_1", "id", "", "ID"], [])).Statement.GetProperty("columns").EnumerateArray().Select(c => c.GetString());
        Assert.Equal(["id", "id_2", "id_1", "id_3", "column_5", "ID"], columns);
    }

    public static TheoryData<object?, string> Cells => new()
    {
        { null, "null" }, { true, "true" }, { (byte)7, "7" }, { -5, "-5" }, { 9007199254740992L, "9007199254740992" }, { 9007199254740993L, "\"9007199254740993\"" },
        { long.MinValue, "\"-9223372036854775808\"" }, { 1.50m, "1.50" }, { 0.1m, "0.1" }, { 123456789012345678.12m, "\"123456789012345678.12\"" }, { decimal.MaxValue, "\"79228162514264337593543950335\"" },
        { 0.1, "0.1" }, { 1.5f, "1.5" }, { double.NaN, "\"NaN\"" },
        { new DateTime(2026, 12, 22, 8, 5, 1), "\"2026-12-22T08:05:01\"" }, { new DateTime(2026, 12, 22, 8, 5, 1, 120, DateTimeKind.Utc), "\"2026-12-22T08:05:01.12Z\"" },
        { new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.FromHours(7)), "\"2026-12-22T08:00:00+07:00\"" }, { new DateOnly(2026, 1, 2), "\"2026-01-02\"" },
        { new TimeOnly(8, 5, 1), "\"08:05:01\"" }, { new TimeSpan(1, 2, 3), "\"01:02:03\"" },
        { Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"), "\"0f8fad5b-d9cb-469f-a165-70867728950e\"" }, { new byte[] { 1, 2, 3 }, "\"<binary:3 bytes>\"" },
        { new[] { 1, 2 }, "[1,2]" }, { new[,] { { 1, 2 }, { 3, 4 } }, "[[1,2],[3,4]]" }, { Array.Empty<int>(), "[]" }, { new string?[] { "a", null }, "[\"a\",null]" }, { "a\nb</x>", "\"a\\nb</x>\"" },
    };

    [Theory]
    [MemberData(nameof(Cells), DisableDiscoveryEnumeration = true)]
    public async Task A_cell_keeps_its_value(object? value, string json) => Assert.Equal(json, await Cell(value));

    [Fact]
    public async Task A_value_the_driver_cannot_read_does_not_fail_the_query()
    {
        var formatter = new ResultFormatter("dev", 0, Cap, null);
        await formatter.AddRowsAsync("SELECT 1", new NamedReader(new DataTable().CreateDataReader(), ["a", "b"], new List<object?[]> { new object?[] { new InvalidCastException(), 1 } }.GetEnumerator()), default);
        Assert.Contains("""[["<unreadable: object>",1]]""", formatter.Complete().Json);
    }

    [Fact]
    public async Task A_long_cell_is_shortened()
    {
        Assert.Equal(4000, JsonDocument.Parse(await Cell(new string('x', 4000))).RootElement.GetString()!.Length);
        Assert.Equal(new string('x', 4000) + "…[truncated 3 chars]", JsonDocument.Parse(await Cell(new string('x', 4003))).RootElement.GetString());
        Assert.Equal(new string('x', 3999) + "…[truncated 3 chars]", JsonDocument.Parse(await Cell(new string('x', 3999) + "🐱z")).RootElement.GetString());
        Assert.EndsWith("chars]", JsonDocument.Parse(await Cell(Enumerable.Range(0, 5000).ToArray())).RootElement.GetString());
        Assert.NotNull(JsonDocument.Parse(await Cell("lone \ud83d surrogate")).RootElement.GetString());
    }

    [Fact]
    public void Failures_map_to_their_codes()
    {
        var redactor = new Redactor([new SourceConfig { Id = "a", Engine = DbEngine.PostgreSql, Password = "s3cret" }]);
        Assert.Contains("TIMEOUT", ToolResponse.From(new TimeoutException(), redactor).Json);
        Assert.Contains("SOURCE_UNAVAILABLE", ToolResponse.From(new ToolException(ErrorCodes.SourceUnavailable, "x"), redactor).Json);
        Assert.Equal("""{"success":false,"error":"bad *** here","code":"EXECUTION_ERROR"}""", ToolResponse.From(new FakeDbException("bad s3cret here"), redactor).Json);
        Assert.True(ToolResponse.From(new FakeDbException(new string('x', 100_000)), redactor).Json.Length < 4_200);
        Assert.DoesNotContain("s3cret", ToolResponse.From(new InvalidOperationException("s3cret"), redactor).Json);
    }

    private sealed class FakeDbException(string message) : DbException(message);

    private sealed class NamedReader(DbDataReader inner, string[] names, IEnumerator<object?[]>? rows = null, Action<int>? onRow = null) : DbDataReader
    {
        private int _row;
        public override string GetName(int ordinal) => names[ordinal];
        public override int FieldCount => names.Length;
        public override bool Read()
        {
            onRow?.Invoke(_row++);
            return rows?.MoveNext() ?? inner.Read();
        }
        public override object GetValue(int ordinal) => (rows is null ? inner.GetValue(ordinal) : rows.Current[ordinal]) switch
        {
            Exception e => throw e,
            var value => value!,
        };
        public override object GetProviderSpecificValue(int ordinal) => throw new InvalidCastException();
        public override object this[int ordinal] => inner[ordinal];
        public override object this[string name] => throw new NotSupportedException();
        public override int Depth => 0;
        public override bool HasRows => inner.HasRows;
        public override bool IsClosed => inner.IsClosed;
        public override int RecordsAffected => -1;
        public override bool NextResult() => false;
        public override bool GetBoolean(int ordinal) => inner.GetBoolean(ordinal);
        public override byte GetByte(int ordinal) => inner.GetByte(ordinal);
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => inner.GetChar(ordinal);
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override string GetDataTypeName(int ordinal) => "object";
        public override DateTime GetDateTime(int ordinal) => inner.GetDateTime(ordinal);
        public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);
        public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);
        public override System.Collections.IEnumerator GetEnumerator() => throw new NotSupportedException();
        public override Type GetFieldType(int ordinal) => typeof(object);
        public override float GetFloat(int ordinal) => inner.GetFloat(ordinal);
        public override Guid GetGuid(int ordinal) => inner.GetGuid(ordinal);
        public override short GetInt16(int ordinal) => inner.GetInt16(ordinal);
        public override int GetInt32(int ordinal) => inner.GetInt32(ordinal);
        public override long GetInt64(int ordinal) => inner.GetInt64(ordinal);
        public override int GetOrdinal(string name) => throw new NotSupportedException();
        public override string GetString(int ordinal) => inner.GetString(ordinal);
        public override int GetValues(object[] values) => inner.GetValues(values);
        public override bool IsDBNull(int ordinal) => inner.IsDBNull(ordinal);
    }
}
