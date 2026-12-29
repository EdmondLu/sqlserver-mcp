using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Features;
using SqlServerMcp.Features.Catalog;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class CompactDescribeAndOutlineTests
{
    private static SqlMetadataService.ColumnInfo Column(string name, string type = "int", short bytes = 4) =>
        new(1, name, type, bytes, SqlMetadataService.NormalizeMaxLengthCharacters(bytes, type),
            18, 4, true, false, false, null, null, null, null);

    [Theory]
    [InlineData("compact")]
    [InlineData(" SUMMARY ")]
    public void CompactPreset_DisablesAllExtras(string mode)
    {
        Assert.Equal(new SqlMetadataService.DescribeTablePreset("compact", false, false, false, false, false, false),
            SqlMetadataService.BuildDescribeTablePreset(mode));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("shape")]
    [InlineData("write_contract")]
    [InlineData("keys")]
    [InlineData("performance")]
    [InlineData("full")]
    public void ExistingPresets_PreserveStructuredColumnsAndOnlyFullEnablesTriggers(string? mode)
    {
        var preset = SqlMetadataService.BuildDescribeTablePreset(mode);
        Assert.Equal(mode == "full", preset.IncludeTriggers);
        var (columns, selection) = SqlMetadataService.FormatDescribeColumns(
            [Column("name", "nvarchar", 100)], preset.Mode == "compact", preset.IncludeDefaults,
            preset.IncludeDescriptions, null, null);
        Assert.Null(selection);
        var item = Assert.IsType<Dictionary<string, object?>>(Assert.Single(columns));
        Assert.Equal(100, item["maxLengthBytes"]);
        Assert.Equal(50, item["maxLengthCharacters"]);
        Assert.True(item.ContainsKey("computedDefinition"));
        Assert.Equal(preset.IncludeDefaults, item.ContainsKey("defaultDefinition"));
        Assert.Equal(preset.IncludeDescriptions, item.ContainsKey("description"));
    }

    [Fact]
    public void CompactColumns_RespectOverridesAndSkipEmptyValues()
    {
        var rows = new[]
        {
            Column("id", "bigint", 8) with { Identity = true, Nullable = false },
            Column("name", "nvarchar", 100) with { Description = "   " },
            Column("list_sql", "nvarchar", -1) with { Description = "列表查询脚本" },
            Column("amount", "decimal") with { DefaultDefinition = "((0))", Nullable = false },
            Column("total") with { Computed = true, ComputedDefinition = "([amount]+1)" }
        };
        var (columns, _) = SqlMetadataService.FormatDescribeColumns(rows, true, true, true, null, null);
        Assert.Equal(new[]
        {
            "id: bigint NOT NULL IDENTITY", "name: nvarchar(50) NULL",
            "list_sql: nvarchar(max) NULL -- 列表查询脚本", "amount: decimal(18,4) NOT NULL DEFAULT ((0))",
            "total: int NULL COMPUTED"
        }, Assert.IsType<string[]>(columns));
        var (minimal, _) = SqlMetadataService.FormatDescribeColumns(rows, true, false, false, null, null);
        Assert.Equal("list_sql: nvarchar(max) NULL", minimal[2]);
        Assert.Equal("amount: decimal(18,4) NOT NULL", minimal[3]);
    }

    [Theory]
    [InlineData("sql", "list_SQL,search_sql,sqlText")]
    [InlineData("*_sql", "list_SQL,search_sql")]
    [InlineData("%_s*l", "list_SQL,search_sql")]
    [InlineData("SQL%", "sqlText")]
    [InlineData("_", "list_SQL,search_sql")]
    [InlineData("s*l*t", "sqlText")]
    [InlineData("*", "id,list_SQL,search_sql,sqlText")]
    [InlineData("id*id", "")]
    public void ColumnPattern_IsCaseInsensitiveAndOnlyStarAndPercentAreWildcards(string pattern, string expected)
    {
        var rows = new[] { Column("id"), Column("list_SQL"), Column("search_sql"), Column("sqlText") };
        var (columns, selection) = SqlMetadataService.FormatDescribeColumns(rows, true, false, false, null, pattern);
        Assert.Equal(expected, string.Join(",", columns.Cast<string>().Select(c => c.Split(':')[0])));
        Assert.Equal(pattern, selection!.ColumnPattern);
        Assert.Equal(columns.Length, selection.ReturnedCount);
    }

    [Fact]
    public void ColumnPattern_IntersectsRequestedNamesWithoutParsingFormattedStrings()
    {
        var rows = new[] { Column("id"), Column("list:sql"), Column("search_sql") };
        var (columns, selection) = SqlMetadataService.FormatDescribeColumns(
            rows, true, false, false, [" ID ", "LIST:sql", "list:sql", "unknown"], "sql");
        Assert.Equal("list:sql: int NULL", Assert.Single(columns));
        Assert.Equal(["LIST:sql"], selection!.Matched);
        Assert.Equal(["ID", "unknown"], selection.Missing);
        Assert.False(selection.AllMatched);
    }

    [Fact]
    public void WideTable_CompactColumnsAreLessThanOneFifthOfStructuredPayload()
    {
        var rows = Enumerable.Range(1, 366).Select(i => Column($"col_{i}", "nvarchar", 100)).ToArray();
        var compact = SqlMetadataService.FormatDescribeColumns(rows, true, false, false, null, null);
        var shape = SqlMetadataService.FormatDescribeColumns(rows, false, false, false, null, null);
        Assert.Equal(366, compact.Columns.Length);
        Assert.True(JsonSerializer.Serialize(compact.Columns).Length * 5 < JsonSerializer.Serialize(shape.Columns).Length);
    }

    [Fact]
    public void Triggers_GroupEventsAndPreserveOverviewFlag()
    {
        var row = new SqlMetadataService.TriggerEventRow(1, "tr", "INSERT", true, true,
            new DateTime(2026, 1, 1), new DateTime(2026, 12, 21));
        var triggers = SqlMetadataService.GroupTriggerEvents(
            [row, row, row with { EventName = "UPDATE" }, row with { Id = 2, Name = "tr2", EventName = null }]);
        var json = JsonSerializer.SerializeToElement(triggers, JsonResponse.Options);
        Assert.Equal(2, json.GetArrayLength());
        Assert.Equal("tr", json[0].GetProperty("name").GetString());
        Assert.True(json[0].GetProperty("isDisabled").GetBoolean());
        Assert.True(json[0].GetProperty("isInsteadOf").GetBoolean());
        Assert.True(json[0].GetProperty("isInsteadOfTrigger").GetBoolean());
        Assert.Equal(row.ModifyDate, json[0].GetProperty("modifyDate").GetDateTime());
        Assert.Equal(["INSERT", "UPDATE"], json[0].GetProperty("events").Deserialize<string[]>()!);
        Assert.Empty(json[1].GetProperty("events").EnumerateArray());
    }

    private static JsonElement Outline(string definition) =>
        JsonSerializer.SerializeToElement(SqlMetadataService.BuildModuleOutline(
            new("dbo", "Sample", "procedure", "SQL_STORED_PROCEDURE", new DateTime(2025, 1, 1),
                new DateTime(2026, 12, 21), true, false, definition)), JsonResponse.Options);

    [Fact]
    public void Outline_UsesOriginalLinesAndExtractsOnlyStaticReferences()
    {
        const string definition = """
            CREATE OR ALTER PROC dbo.Sample
                @id bigint,
                @amount decimal(18,4) = NULL OUTPUT
            AS
            -- 一、准备
            CREATE TABLE #t (id bigint);
            SELECT id INTO ##other FROM #t;
            DECLARE @data TABLE (id bigint);
            ;WITH src AS (SELECT id FROM #t)
            SELECT * FROM src;
            EXEC [dbo].[Rebuild] @id;
            EXEC(N'CREATE TABLE #hidden (id int)');
            DROP TABLE #t;
            SELECT 1 AS id INTO #T;
            """;
        var json = Outline(definition);
        Assert.Equal(14, json.GetProperty("lineCount").GetInt32());
        Assert.Equal(definition.Length, json.GetProperty("definitionLength").GetInt32());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(definition))).ToLowerInvariant(),
            json.GetProperty("definitionSha256").GetString());
        Assert.Equal(new DateTime(2026, 12, 21), json.GetProperty("modifyDate").GetDateTime());
        Assert.Equal("outline", json.GetProperty("selection").GetProperty("mode").GetString());
        Assert.False(json.GetProperty("selection").GetProperty("includeLineNumbers").GetBoolean());
        foreach (var field in new[] { "definition", "slices", "lines" })
        {
            Assert.Equal(JsonValueKind.Null, json.GetProperty(field).ValueKind);
        }

        var outline = json.GetProperty("outline");
        var parameters = outline.GetProperty("parameters");
        Assert.Equal("@id", parameters[0].GetProperty("name").GetString());
        Assert.False(parameters[0].GetProperty("hasDefault").GetBoolean());
        Assert.Equal("decimal(18,4)", parameters[1].GetProperty("dataType").GetString());
        Assert.True(parameters[1].GetProperty("hasDefault").GetBoolean());
        Assert.True(parameters[1].GetProperty("isOutput").GetBoolean());
        Assert.Equal(3, parameters[1].GetProperty("line").GetInt32());
        var tables = outline.GetProperty("tempTables");
        Assert.Equal(2, tables.GetArrayLength());
        Assert.Equal("#t", tables[0].GetProperty("name").GetString());
        Assert.Equal("create_table", tables[0].GetProperty("kind").GetString());
        Assert.Equal("select_into", tables[1].GetProperty("kind").GetString());
        Assert.Equal(7, tables[1].GetProperty("line").GetInt32());
        Assert.Equal(5, outline.GetProperty("sectionComments")[0].GetProperty("line").GetInt32());
        foreach (var (field, name, line) in new[] { ("tableVariables", "@data", 8), ("ctes", "src", 9), ("calledProcedures", "dbo.Rebuild", 11) })
        {
            var item = Assert.Single(outline.GetProperty(field).EnumerateArray());
            Assert.Equal(name, item.GetProperty("name").GetString());
            Assert.Equal(line, item.GetProperty("line").GetInt32());
        }
    }

    [Fact]
    public void Outline_HandlesInvalidSyntaxAndBoundsComments()
    {
        var json = Outline("CREATE PROC dbo.Bad AS\r\n-- ok\r\n  -- Step 1 " + new string('x', 200)
            + "\r\nSELECT FROM;\r\n-- 二、结束\r\n");
        Assert.Equal(5, json.GetProperty("lineCount").GetInt32());
        var comments = json.GetProperty("outline").GetProperty("sectionComments");
        Assert.Equal(2, comments.GetArrayLength());
        Assert.Equal(3, comments[0].GetProperty("line").GetInt32());
        Assert.Equal(120, comments[0].GetProperty("text").GetString()!.Length);
        Assert.Equal(5, comments[1].GetProperty("line").GetInt32());
    }

    [Fact]
    public void Outline_CapsEachCollectionAndSkipsCommentLikeTextInsideStrings()
    {
        var script = "CREATE PROC dbo.Sample AS\nSELECT N'\n-- fake header\n';\n"
            + string.Join("\n", Enumerable.Range(1, 65).Select(i =>
                $"-- {i}. step\nCREATE TABLE #t{i} (id int); DECLARE @d{i} TABLE (id int);\n"
                + $";WITH c{i} AS (SELECT 1 AS id) SELECT * FROM c{i}; EXEC dbo.DoWork;"));
        var outline = Outline(script).GetProperty("outline");
        Assert.Equal(50, outline.GetProperty("tempTables").GetArrayLength());
        Assert.Equal(50, outline.GetProperty("tableVariables").GetArrayLength());
        Assert.Equal(50, outline.GetProperty("ctes").GetArrayLength());
        Assert.Equal(60, outline.GetProperty("calledProcedures").GetArrayLength());
        Assert.Equal(40, outline.GetProperty("sectionComments").GetArrayLength());
        Assert.Equal(5, outline.GetProperty("sectionComments")[0].GetProperty("line").GetInt32());
    }

    [Theory]
    [InlineData(null, "2026-12-21", null, "modify_date", SqlDbType.DateTime2)]
    [InlineData(" ", "2026-12-21T00:00:00+08:00", "relevance", "modify_date", SqlDbType.DateTimeOffset)]
    [InlineData("items", "2026-12-21T00:00:00.1234567Z", null, "relevance", SqlDbType.DateTimeOffset)]
    [InlineData("items", "2026-12-21T15:30", " NAME ", "name", SqlDbType.DateTime2)]
    [InlineData("items", "2026-12-21", "modify_date", "modify_date", SqlDbType.DateTime2)]
    public void FindObjects_BindsDatesAndGeneratesValidReadOnlySql(
        string? keyword, string since, string? sort, string expected, SqlDbType dateType)
    {
        var filter = CatalogService.BuildFindObjectsFilter(keyword, ["trigger"], since, sort);
        var query = SqlMetadataService.BuildFindObjectsQuery(filter);
        Assert.Equal(expected, filter.SortBy);
        Assert.Equal(dateType, query.Parameters.Single(p => p.ParameterName == "@modifiedSince").SqlDbType);
        Assert.Equal("TR", query.Parameters.Single(p => p.ParameterName == "@type0").Value);
        Assert.Equal("trigger", ObjectTypeMapper.ToPublicType("TR"));
        Assert.Contains("OBJECT_NAME(O.parent_object_id)", query.Sql);
        Assert.Contains("O.create_date, O.modify_date", query.Sql);
        Assert.Contains("O.modify_date >=", query.Sql);
        Assert.DoesNotContain(since, query.Sql);
        Assert.Contains(expected switch
        {
            "name" => "ORDER BY schema_name, object_name",
            "modify_date" => "ORDER BY modify_date DESC, schema_name, object_name",
            _ => "ORDER BY matched_object_name DESC"
        }, query.Sql);
        var parsed = new TSql160Parser(true).Parse(new StringReader(query.Sql), out var errors);
        Assert.Empty(errors);
        Assert.IsType<SelectStatement>(Assert.Single(Assert.Single(Assert.IsType<TSqlScript>(parsed).Batches).Statements));
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(" ", " ", "name")]
    [InlineData("x", "12/21/2026", null)]
    [InlineData(null, "2026-02-29", null)]
    [InlineData(null, "2026-12-21T25:00:00+08:00", null)]
    [InlineData("x", null, "order by name")]
    public void FindObjects_InvalidInputsFailBeforeQuerying(string? keyword, string? since, string? sort)
    {
        var error = Assert.Throws<SqlMcpException>(() => CatalogService.BuildFindObjectsFilter(keyword, null, since, sort));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
        if (string.IsNullOrWhiteSpace(keyword) && string.IsNullOrWhiteSpace(since))
        {
            Assert.Equal("Either 'keyword' or 'modifiedSince' is required.", error.Message);
        }
    }

    [Fact]
    public async Task FindObjects_PagesByObjectAndRejectsCursorWithChangedFilters()
    {
        var options = new SqlServerMcpOptions { Database = "SampleDb", Server = "localhost", CredentialTarget = "stub" };
        var factory = new SqlConnectionFactory(options, new MissingCredentialReader());
        var service = new SqlMetadataService(options, factory,
            new ReadonlySqlGuard(options), ToolResponse.GetSuccessPayloadLengthBytes);
        var query = CatalogService.BuildFindObjectsFilter("order", ["trigger", "table"], "2026-12-21", "name");
        var trigger = new SqlMetadataService.ObjectMatchRow(1, "dbo", "OrderAudit", "TR", "SQL_TRIGGER",
            null, "Orders", new DateTime(2026, 1, 1), new DateTime(2026, 12, 21), null,
            true, false, false, false, false);
        var table = trigger with { ObjectId = 2, ObjectType = "U", ObjectName = "Orders", ParentObject = null };
        var page = JsonSerializer.SerializeToElement(
            service.Catalog.BuildFindObjectsPage([trigger, table], query, 1, null, 0), JsonResponse.Options);
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal("trigger", item.GetProperty("type").GetString());
        Assert.Equal("Orders", item.GetProperty("parentObject").GetString());
        Assert.Equal(trigger.CreateDate, item.GetProperty("createDate").GetDateTime());
        Assert.Equal(trigger.ModifyDate, item.GetProperty("modifyDate").GetDateTime());
        var next = page.GetProperty("nextRequest");
        Assert.Equal("2026-12-21", next.GetProperty("modifiedSince").GetString());
        Assert.Equal("name", next.GetProperty("sortBy").GetString());
        var cursor = next.GetProperty("cursor").GetString();
        Assert.False(string.IsNullOrEmpty(cursor));
        var invalid = await Assert.ThrowsAsync<SqlMcpException>(() =>
            service.Catalog.FindObjectsAsync(query.Keyword, query.ObjectTypes, 1, cursor, modifiedSince: query.ModifiedSince, sortBy: "modify_date"));
        Assert.Equal(ErrorCodes.ConfigInvalid, invalid.ErrorCode);
        Assert.Contains("cursor", invalid.Message);

        var accepted = await Assert.ThrowsAsync<SqlMcpException>(() =>
            service.Catalog.FindObjectsAsync(query.Keyword, query.ObjectTypes, 1, cursor, modifiedSince: query.ModifiedSince, sortBy: query.SortBy));
        Assert.Equal(ErrorCodes.CredentialNotFound, accepted.ErrorCode);

        var wide = Enumerable.Repeat(table, 20_001).ToArray();
        var capped = JsonSerializer.SerializeToElement(service.Catalog.BuildFindObjectsPage(wide, query, 2, cursor, 1), JsonResponse.Options);
        Assert.True(capped.GetProperty("scanTruncated").GetBoolean());
        Assert.Equal(1, capped.GetProperty("count").GetInt32());
        Assert.NotEqual(cursor, capped.GetProperty("nextCursor").GetString());
    }

    private sealed class MissingCredentialReader : IWindowsCredentialReader
    {
        public WindowsCredential ReadGenericCredential(string target) =>
            throw new SqlMcpException(ErrorCodes.CredentialNotFound, "Stubbed connection.");
    }

    [Fact]
    public void FindObjects_CursorFingerprintBindsEveryFilterAndEffectiveSort()
    {
        var filter = CatalogService.BuildFindObjectsFilter("item's", ["table"], "2026-12-21", null);
        var query = SqlMetadataService.BuildFindObjectsQuery(filter);
        Assert.DoesNotContain("item's", query.Sql);
        Assert.Equal("%item's%", query.Parameters.Single(p => p.ParameterName == "@term0").Value);
        Assert.Equal(filter.Fingerprint, CatalogService.BuildFindObjectsFilter("item's", ["TABLE"], "2026-12-21", "relevance").Fingerprint);
        Assert.NotEqual(filter.Fingerprint, CatalogService.BuildFindObjectsFilter("item", ["table"], "2026-12-21", null).Fingerprint);
        Assert.NotEqual(filter.Fingerprint, CatalogService.BuildFindObjectsFilter("item's", ["trigger"], "2026-12-21", null).Fingerprint);
        Assert.NotEqual(filter.Fingerprint, CatalogService.BuildFindObjectsFilter("item's", ["table"], null, null).Fingerprint);
        Assert.NotEqual(filter.Fingerprint, CatalogService.BuildFindObjectsFilter("item's", ["table"], "2026-12-21", "name").Fingerprint);
    }
}
