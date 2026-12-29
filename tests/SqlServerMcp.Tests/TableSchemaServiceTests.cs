using System.Text.Json;
using SqlServerMcp.Core;
using SqlServerMcp.Features;
using SqlServerMcp.Infrastructure;
using static SqlServerMcp.Sql.SqlMetadataService;

namespace SqlServerMcp.Tests;

public sealed class TableSchemaServiceTests
{
    private readonly List<string> _reads = [];

    private Task<TableStructure> ReadStructure(string schema, string name, CancellationToken token)
    {
        _reads.Add("columns");
        token.ThrowIfCancellationRequested();
        var table = new DbObjectInfo(1, schema, "T", "U", "USER_TABLE", default, default, "table description");
        var resolution = new StructureObjectResolution(table, schema, name, "T", true, false);
        ColumnInfo id = new(1, "id", "int", 4, null, 10, 0, false, false, false, null, "df_id", "(1)", "key");
        return Task.FromResult(new TableStructure(resolution, [id, id with { Ordinal = 2, Name = "value" }],
            () => Read<object[]>("indexes", [1]), () => Read<object>("constraints", new { count = 2 }),
            () => Read<object[]>("foreignKeys", [3]), () => Read<object[]>("triggers", [4])));

        Task<T> Read<T>(string section, T value)
        {
            _reads.Add(section);
            return Task.FromResult(value);
        }
    }

    [Theory]
    [InlineData(null, "columns")]
    [InlineData(" FULL ", "columns,indexes,constraints,foreignKeys,triggers")]
    [InlineData("performance", "columns,indexes")]
    [InlineData("write_contract", "columns,constraints,foreignKeys")]
    [InlineData("keys", "columns,indexes,constraints,foreignKeys")]
    [InlineData("compact", "columns")]
    public async Task ReadsOnlySelectedSectionsInOrder(string? mode, string expected)
    {
        var result = await new TableSchemaService(ReadStructure).DescribeTableAsync(
            "dbo", "vwp_T", mode, null, null, null, null, null, null, default);
        Assert.Equal(expected.Split(','), _reads);
        var json = JsonSerializer.SerializeToElement(result, JsonResponse.Options);
        Assert.Equal("T", json.GetProperty("name").GetString());
        Assert.Equal("vwp_T", json.GetProperty("resolution").GetProperty("requestedName").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("totalColumnCount").ValueKind);
        foreach (var section in new[] { "indexes", "constraints", "foreignKeys", "triggers" })
        {
            Assert.Equal(_reads.Contains(section), json.GetProperty("includes").GetProperty(section).GetBoolean());
            Assert.Equal(_reads.Contains(section), json.GetProperty(section).ValueKind != JsonValueKind.Null);
        }
    }

    [Fact]
    public async Task ExplicitFlagsOverridePresetsAndIntersectColumnFilters()
    {
        var service = new TableSchemaService(ReadStructure);
        var result = await service.DescribeTableAsync("dbo", "vwp_T", "summary", ["Id", "value", "absent"],
            true, false, null, true, true, default, "i%", true);
        Assert.Equal(["columns", "indexes", "triggers"], _reads);
        var json = JsonSerializer.SerializeToElement(result, JsonResponse.Options);
        Assert.Equal("compact", json.GetProperty("mode").GetString());
        Assert.Equal("table description", json.GetProperty("description").GetString());
        Assert.Equal(2, json.GetProperty("totalColumnCount").GetInt32());
        Assert.Equal(1, json.GetProperty("columnCount").GetInt32());
        Assert.Equal("id: int NOT NULL DEFAULT (1) -- key", json.GetProperty("columns")[0].GetString());
        Assert.Equal(["value", "absent"], json.GetProperty("columnSelection").GetProperty("missing").Deserialize<string[]>()!);

        _reads.Clear();
        result = await service.DescribeTableAsync("dbo", "vwp_T", "full", null,
            false, false, false, false, false, default, includeTriggers: false);
        Assert.Equal(["columns"], _reads);
        json = JsonSerializer.SerializeToElement(result, JsonResponse.Options);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("description").ValueKind);
        Assert.False(json.GetProperty("columns")[0].TryGetProperty("defaultDefinition", out _));
    }

    [Fact]
    public async Task InvalidModeAndCancellationStopBeforeReadingOptionalSections()
    {
        var service = new TableSchemaService(ReadStructure);
        Task<object> Describe(string mode, CancellationToken token) =>
            service.DescribeTableAsync("dbo", "vwp_T", mode, null, null, null, null, null, null, token);
        var invalid = await Assert.ThrowsAsync<SqlMcpException>(() => Describe("bad", default));
        Assert.Equal(ErrorCodes.ConfigInvalid, invalid.ErrorCode);
        Assert.Empty(_reads);
        var token = new CancellationToken(true);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Describe("full", token));
        Assert.Equal(token, error.CancellationToken);
        Assert.Equal(["columns"], _reads);
    }
}
