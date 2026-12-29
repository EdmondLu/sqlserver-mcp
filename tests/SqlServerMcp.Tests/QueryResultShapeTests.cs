using System.Data;
using System.Data.Common;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class QueryResultShapeTests
{
    [Fact]
    public void DuplicateColumns_DoNotOverwriteValuesOrStealExistingNames()
    {
        string[] names = ["id", "ID", "id_2", "", "column4", "", "name"];
        var keys = QueryResultShape.BuildColumnKeys(names);
        Assert.Equal(new[] { "id", "ID_3", "id_2", "column4_2", "column4", "column6", "name" }, keys);
        var row = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < keys.Length; i++)
        {
            row.Add(keys[i], i);
        }
        Assert.Equal(names.Length, row.Count);
        Assert.Equal(1, row["ID_3"]);
        Assert.Equal(2, row["id_2"]);
    }

    [Fact]
    public void DistinctColumns_KeepOriginalKeysAndOrder()
    {
        string[] names = ["id", "名称", "two words", "amount"];
        Assert.Equal(names, QueryResultShape.BuildColumnKeys(names));
    }

    [Theory]
    [InlineData("A😀B", 2, "A...<truncated>")]
    [InlineData("A😀B", 3, "A😀...<truncated>")]
    [InlineData("A😀B", 4, "A😀B")]
    [InlineData("ABC", 2, "AB...<truncated>")]
    [InlineData("", 1, "")]
    public void Truncation_DoesNotSplitSurrogatePairs(string text, int limit, string expected)
    {
        Assert.Equal(expected, QueryResultShape.TruncateText(text, limit));
    }

    [Theory]
    [InlineData("bigint", 8, 19, 0, "bigint", 8)]
    [InlineData("nvarchar", 200, null, null, "nvarchar(200)", 200)]
    [InlineData("nvarchar", 1073741823, null, null, "nvarchar(max)", -1)]
    [InlineData("varbinary", int.MaxValue, null, null, "varbinary(max)", -1)]
    [InlineData("varchar", -1, null, null, "varchar(max)", -1)]
    [InlineData("decimal", 17, 18, 4, "decimal(18,4)", 17)]
    [InlineData("datetime2", 8, null, 3, "datetime2(3)", 8)]
    [InlineData("time", 5, null, 0, "time(0)", 5)]
    public void ColumnTypes_UseSqlFacets(string type, int size, int? precision, int? scale, string expected, int length)
    {
        var column = SqlMetadataService.BuildResultColumn("id", "id_2", 1, type, new TestColumn(size, precision, scale));
        var json = JsonSerializer.SerializeToElement(column, JsonResponse.Options);
        Assert.Equal(type, json.GetProperty("dataType").GetString());
        Assert.Equal(expected, json.GetProperty("sqlType").GetString());
        Assert.True(json.GetProperty("nullable").GetBoolean());
        Assert.Equal(length, json.GetProperty("maxLength").GetInt32());
        Assert.Equal(precision, json.GetProperty("precision").Deserialize<int?>());
        Assert.Equal(scale, json.GetProperty("scale").Deserialize<int?>());
    }

    [Theory]
    [InlineData("objects", false)]
    [InlineData("compact", true)]
    public async Task QueryRows_PreserveOrdinalsNullsAndTruncation(string format, bool includeTypes)
    {
        var service = CreateService();
        using var table = new DataTable();
        table.Columns.Add("z", typeof(long));
        table.Columns.Add("a", typeof(string));
        table.Columns.Add("empty", typeof(string));
        table.Rows.Add(0L, "skip", "");
        table.Rows.Add(long.MaxValue, new string('x', 101), DBNull.Value);
        table.Rows.Add(2L, "later", "");
        using var reader = table.CreateDataReader();
        var set = await service.ReadResultSetAsync(reader, 1, 1, includeTypes, format, 0, default);
        Assert.True(set.RowLimitTruncated);
        Assert.Equal(1, set.TextValuesTruncated);
        Assert.Equal(["a"], set.ColumnsWithTruncatedText);
        var query = SqlMetadataService.BuildReadonlyQueryResult(set.Columns, set.Rows, true, null, "next",
            true, 1, ["a"], 1, 100, 1, set.EstimatedBytes, "maxRows,maxTextLength", null, "SELECT 1",
            null, [], 1, rowFormat: format, includeColumnTypes: includeTypes);
        service.EnsureQueryResultBudget(query);
        var json = JsonSerializer.SerializeToElement(query, JsonResponse.Options);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("sourceFile").ValueKind);
        Assert.Equal(format, json.GetProperty("rowFormat").GetString());
        var column = json.GetProperty("columns")[1];
        Assert.Equal(1, column.GetProperty("ordinal").GetInt32());
        Assert.Equal(includeTypes, column.TryGetProperty("sqlType", out _));
        var row = Assert.Single(json.GetProperty("rows").EnumerateArray());
        if (format == "compact")
        {
            Assert.Equal(3, row.GetArrayLength());
            Assert.Equal(long.MaxValue.ToString(), row[0].GetString());
            Assert.EndsWith("...<truncated>", row[1].GetString());
            Assert.Equal(JsonValueKind.Null, row[2].ValueKind);
        }
        else
        {
            Assert.Equal(["name", "key", "ordinal", "dataType"], column.EnumerateObject().Select(p => p.Name));
            Assert.Equal(long.MaxValue.ToString(), row.GetProperty("z").GetString());
            Assert.EndsWith("...<truncated>", row.GetProperty("a").GetString());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("empty").ValueKind);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CompactBatch_RowsAlignWithEachResultSetsColumns(int count)
    {
        var service = CreateService();
        using var first = new DataTable();
        first.Columns.Add("id", typeof(int));
        first.Rows.Add(42);
        using var second = new DataTable();
        second.Columns.Add("name", typeof(string));
        second.Columns.Add("value", typeof(int));
        second.Rows.Add("x", 7);
        using var reader = new DataTableReader([first, second]);
        var set = await service.ReadResultSetAsync(reader, 5, 0, true, "compact", 0, default);
        var sets = new List<object> { set.ToBatchResultSet(0, 5, 100) };
        if (count == 2)
        {
            Assert.True(await reader.NextResultAsync());
            set = await service.ReadResultSetAsync(reader, 5, 0, true, "compact", set.EstimatedBytes, default);
            sets.Add(set.ToBatchResultSet(1, 5, 100));
        }

        var batch = SqlMetadataService.BuildReadonlyBatchResult(set.Columns, set.Rows, sets, count, count,
            false, 0, [], 5, 500, 100, 1, set.EstimatedBytes, null, [], 1, rowFormat: "compact");
        service.EnsureQueryResultBudget(batch);
        var json = JsonSerializer.SerializeToElement(batch, JsonResponse.Options);
        Assert.Equal("compact", json.GetProperty("rowFormat").GetString());
        Assert.Equal(count, json.GetProperty("totalRowCount").GetInt32());
        var firstSet = count == 1 ? json : json.GetProperty("resultSets")[0];
        Assert.Equal(42, Assert.Single(firstSet.GetProperty("rows")[0].EnumerateArray()).GetInt32());
        if (count == 2)
        {
            var secondSet = json.GetProperty("resultSets")[1];
            Assert.Equal("value", secondSet.GetProperty("columns")[1].GetProperty("key").GetString());
            Assert.Equal(7, secondSet.GetProperty("rows")[0][1].GetInt32());
        }
    }

    [Fact]
    public async Task CompactRows_BudgetCountsActualSerializedShapeAndEarlierResults()
    {
        var service = CreateService();
        using var table = new DataTable();
        table.Columns.Add(new string('x', 3000), typeof(int));
        for (var i = 0; i < 400; i++)
        {
            table.Rows.Add(i);
        }

        using var compactReader = table.CreateDataReader();
        var compact = await service.ReadResultSetAsync(compactReader, 400, 0, false, "compact", 0, default);
        service.EnsureQueryResultBudget(compact.ToBatchResultSet(0, 400, 100));
        using var objectReader = table.CreateDataReader();
        var objects = await service.ReadResultSetAsync(objectReader, 400, 0, false, "objects", 0, default);
        var error = Assert.Throws<SqlMcpException>(() => service.EnsureQueryResultBudget(objects.ToBatchResultSet(0, 400, 100)));
        Assert.Equal(ErrorCodes.ResultTooLarge, error.ErrorCode);

        using var overBudget = table.CreateDataReader();
        var cumulative = await Assert.ThrowsAsync<SqlMcpException>(() =>
            service.ReadResultSetAsync(overBudget, 400, 0, false, "compact", 1024 * 1024, default));
        Assert.Equal(ErrorCodes.ResultTooLarge, cumulative.ErrorCode);
    }

    private static SqlMetadataService CreateService()
    {
        var options = new SqlServerMcpOptions
        {
            Server = "offline.invalid",
            Database = "SampleDb",
            CredentialTarget = "unused",
            Limits = new LimitOptions { MaxTextLength = 100, MaxResultMb = 1 }
        };
        return new SqlMetadataService(options,
            new SqlConnectionFactory(options, new OfflineReader()),
            new ReadonlySqlGuard(options), ToolResponse.GetSuccessPayloadLengthBytes);
    }

    private sealed class OfflineReader : IWindowsCredentialReader
    {
        public WindowsCredential ReadGenericCredential(string target) => throw new InvalidOperationException();
    }

    private sealed class TestColumn : DbColumn
    {
        internal TestColumn(int size, int? precision, int? scale)
        {
            ColumnSize = size;
            NumericPrecision = precision;
            NumericScale = scale;
            AllowDBNull = true;
        }
    }
}
