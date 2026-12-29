using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Core.Validation;
using SqlServerMcp.Features.Validation;
using SqlServerMcp.Features.Diagnostics;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class AuditGapRegressionTests
{
    [Fact]
    public void ReadonlySqlGuard_CrossDatabaseHintUsesDynamicCurrentDatabase()
    {
        var options = CreateOptions(database: "MainDb", allowedDatabases: ["MainDb", "AltDb"], allowCrossDatabase: false);
        var guard = new ReadonlySqlGuard(options);

        var queryEx = Assert.Throws<SqlMcpException>(() =>
            guard.ValidateReadonlyQuery("SELECT * FROM AltDb.dbo.Orders;", "AltDb"));
        Assert.Equal(ErrorCodes.SqlGuardRejected, queryEx.ErrorCode);
        Assert.Contains("matches current database 'AltDb'", queryEx.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("MainDb", queryEx.Detail, StringComparison.Ordinal);

        var showplanEx = Assert.Throws<SqlMcpException>(() =>
            guard.ValidateShowplanQuery("SELECT * FROM AltDb.dbo.Orders;", "AltDb"));
        Assert.Equal(ErrorCodes.SqlGuardRejected, showplanEx.ErrorCode);
        Assert.Contains("matches current database 'AltDb'", showplanEx.Detail, StringComparison.Ordinal);

        var batchWrongDbEx = Assert.Throws<SqlMcpException>(() =>
            guard.ValidateReadonlyBatch("SELECT * FROM MainDb.dbo.Orders;", "AltDb"));
        Assert.Equal(ErrorCodes.SqlGuardRejected, batchWrongDbEx.ErrorCode);
        Assert.DoesNotContain("matches current database", batchWrongDbEx.Detail, StringComparison.Ordinal);
        Assert.Contains("当前库请去掉库名前缀", batchWrongDbEx.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadonlySqlGuard_RejectsSchemaQualifiedTempObjects()
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        foreach (var unsafeSql in new[]
        {
            "CREATE TABLE dbo.#tmp (Id INT); SELECT * FROM dbo.#tmp;",
            "SELECT 1 AS Id INTO dbo.#tmp; SELECT * FROM dbo.#tmp;",
            "INSERT INTO dbo.#tmp VALUES (1); SELECT 1;",
            "CREATE TABLE #t (Id INT); CREATE INDEX IX_t ON dbo.#t (Id); SELECT * FROM #t;"
        })
        {
            var batchEx = Assert.Throws<SqlMcpException>(() => guard.ValidateReadonlyBatch(unsafeSql));
            Assert.Equal(ErrorCodes.SqlGuardRejected, batchEx.ErrorCode);
        }
    }

    [Fact]
    public void ReadonlySqlGuard_BatchRequiresRowReturningResultSet()
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        var setVarEx = Assert.Throws<SqlMcpException>(() =>
            guard.ValidateReadonlyBatch("DECLARE @v INT; SELECT @v = 1;"));
        Assert.Equal(ErrorCodes.SqlGuardRejected, setVarEx.ErrorCode);

        var selectIntoOnlyEx = Assert.Throws<SqlMcpException>(() =>
            guard.ValidateReadonlyBatch("SELECT 1 AS Id INTO #tmp;"));
        Assert.Equal(ErrorCodes.SqlGuardRejected, selectIntoOnlyEx.ErrorCode);

        guard.ValidateReadonlyBatch("SELECT 1 AS Id INTO #tmp; SELECT * FROM #tmp;");
    }

    [Fact]
    public void ReadonlySqlGuard_SupportsSingleLayerTempCteUpdateAndDelete_AndRejectsUnsafeCtes()
    {
        var guard = new ReadonlySqlGuard(CreateOptions());

        guard.ValidateReadonlyBatch(
            "CREATE TABLE #t (Id INT, Flag INT); " +
            "INSERT INTO #t VALUES (1, 0); " +
            "WITH c AS (SELECT Id, Flag FROM #t WHERE Id = 1) UPDATE c SET Flag = 1; " +
            "SELECT * FROM #t;");

        guard.ValidateReadonlyBatch(
            "DECLARE @t TABLE (Id INT); " +
            "INSERT INTO @t VALUES (1); " +
            "WITH c AS (SELECT Id FROM @t WHERE Id = 1) DELETE FROM c; " +
            "SELECT * FROM @t;");

        Assert.Throws<SqlMcpException>(() =>
            guard.ValidateReadonlyBatch("WITH c AS (SELECT Id FROM dbo.Orders) DELETE FROM c; SELECT 1;"));

        Assert.Throws<SqlMcpException>(() =>
            guard.ValidateReadonlyBatch(
                "CREATE TABLE #t1 (Id INT); CREATE TABLE #t2 (Id INT); " +
                "WITH j AS (SELECT a.Id FROM #t1 a INNER JOIN #t2 b ON a.Id = b.Id) DELETE FROM j; " +
                "SELECT 1;"));

        Assert.Throws<SqlMcpException>(() =>
            guard.ValidateReadonlyBatch(
                "CREATE TABLE #t (Id INT, ParentId INT); " +
                "WITH r AS (SELECT Id, ParentId FROM #t UNION ALL SELECT t.Id, t.ParentId FROM #t t INNER JOIN r ON t.ParentId = r.Id) DELETE FROM r; " +
                "SELECT * FROM #t;"));
    }

    [Fact]
    public void Options_ResolveOptionalQualifiedObject_ThrowsOnExplicitNonDefaultSchemaConflict()
    {
        var options = CreateOptions(database: "MainDb", allowedDatabases: ["MainDb", "AltDb"]);

        Assert.Equal(("MainDb", "sales", "Orders"), options.ResolveOptionalQualifiedObject(null, "dbo", "sales.Orders", "MainDb"));
        Assert.Equal(("MainDb", "sales", "Orders"), options.ResolveOptionalQualifiedObject(null, "[dbo]", "[sales].[Orders]", "MainDb"));
        Assert.Equal(("MainDb", "sales", "Orders"), options.ResolveOptionalQualifiedObject(null, null, "MainDb.sales.Orders", "MainDb"));
        Assert.Equal(("MainDb", "sales", "Orders"), options.ResolveOptionalQualifiedObject(null, "sales", "sales.Orders", "MainDb"));

        var twoPartConflict = Assert.Throws<SqlMcpException>(() =>
            options.ResolveOptionalQualifiedObject(null, "hr", "sales.Orders", "MainDb"));
        Assert.Equal(ErrorCodes.ConfigInvalid, twoPartConflict.ErrorCode);

        var threePartConflict = Assert.Throws<SqlMcpException>(() =>
            options.ResolveOptionalQualifiedObject(null, "hr", "AltDb.sales.Orders", "MainDb"));
        Assert.Equal(ErrorCodes.ConfigInvalid, threePartConflict.ErrorCode);
    }

    [Fact]
    public void DeploymentInputRecords_DefaultSchemaToDboInRecordsAndToolSchemas()
    {
        var module = new DeploymentModuleInput("P_Sample", "procs/P_Sample.sql");
        Assert.Equal("dbo", module.Schema);
        Assert.False(JsonSerializer.SerializeToElement(module, JsonResponse.Options).TryGetProperty("database", out _));

        var table = new DeploymentTableInput("Orders", "tables/Orders.sql");
        Assert.Equal("dbo", table.Schema);
        Assert.False(table.IncludeDescriptions);
        Assert.False(JsonSerializer.SerializeToElement(table, JsonResponse.Options).TryGetProperty("database", out _));

        var deserializedModule = JsonSerializer.Deserialize<DeploymentModuleInput>(
            """{"name":"P_Sample","filePath":"procs/P_Sample.sql"}""",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(deserializedModule);
        Assert.Equal("dbo", deserializedModule.Schema);

        using var host = new V4ToolTestHost();
        var properties = host.Tools["verify_deployment_set"].ProtocolTool.InputSchema.GetProperty("properties");
        foreach (var field in new[] { "modules", "tables" })
        {
            var item = properties.GetProperty(field).GetProperty("items");
            var required = item.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("name", required);
            Assert.Contains("filePath", required);
            Assert.DoesNotContain("schema", required);
            Assert.False(item.GetProperty("properties").TryGetProperty("database", out _));
        }
    }

    [Fact]
    public async Task Filter_StripsOptionalNullsRecursivelyButPreservesFreeFormValues()
    {
        using var host = new V4ToolTestHost();
        var describe = await host.CallAsync("describe_table",
            """{"name":"dbo.Orders","schema":null,"includeIndexes":null}""", error: true, terminal: (ctx, ct) =>
            {
                Assert.False(ctx.Params!.Arguments!.ContainsKey("schema"));
                Assert.False(ctx.Params.Arguments.ContainsKey("includeIndexes"));
                return host.Tools["describe_table"].InvokeAsync(ctx, ct);
            });
        Assert.Equal(ErrorCodes.CredentialNotFound, describe.GetProperty("errorCode").GetString());

        var query = await host.CallAsync("run_readonly_query",
            """{"sql":"SELECT @p","parameters":{"@p":null},"maxRows":null}""", error: true, terminal: (ctx, ct) =>
            {
                var args = ctx.Params!.Arguments!;
                Assert.False(args.ContainsKey("maxRows"));
                Assert.Equal(JsonValueKind.Null, args["parameters"].GetProperty("@p").ValueKind);
                return host.Tools["run_readonly_query"].InvokeAsync(ctx, ct);
            });
        Assert.Equal(ErrorCodes.CredentialNotFound, query.GetProperty("errorCode").GetString());

        var batch = await host.CallAsync("batch_metadata",
            """{"requests":[{"operation":"describe_table","name":"Orders","schema":null,"columns":null}]}""",
            terminal: (ctx, ct) =>
            {
                var request = ctx.Params!.Arguments!["requests"][0];
                Assert.False(request.TryGetProperty("schema", out _));
                Assert.False(request.TryGetProperty("columns", out _));
                return host.Tools["batch_metadata"].InvokeAsync(ctx, ct);
            });
        var firstItem = Assert.Single(batch.GetProperty("items").EnumerateArray());
        Assert.False(firstItem.GetProperty("ok").GetBoolean());
        Assert.Equal(ErrorCodes.CredentialNotFound, firstItem.GetProperty("error").GetProperty("errorCode").GetString());
    }

    [Theory]
    [InlineData("batch_metadata", """{"requests":[{"operation":"describe_table","name":"Orders","bogusParam":1}]}""", "requests[0].bogusParam")]
    [InlineData("verify_deployment_set", """{"modules":[{"name":"P1","filePath":"p1.sql","schema":null,"extraField":true}]}""", "modules[0].extraField")]
    public async Task Filter_ReportsUnknownNestedFields(string tool, string arguments, string field)
    {
        using var host = new V4ToolTestHost();
        var error = await host.CallAsync(tool, arguments, error: true);
        Assert.Equal(ErrorCodes.ConfigInvalid, error.GetProperty("errorCode").GetString());
        var unknown = error.GetProperty("errorDetails").GetProperty("unknownParameters");
        Assert.Equal(field, Assert.Single(unknown.EnumerateArray()).GetString());
        Assert.Equal(0, host.CredentialReads);
    }

    [Fact]
    public async Task Filter_ForwardsExceptionMetadata()
    {
        using var host = new V4ToolTestHost();
        var error = await host.CallAsync("describe_table", """{"name":"Orders"}""", error: true, terminal: async (_, ct) =>
        {
            await Task.Delay(15, ct);
            throw new SqlMcpException(
                ErrorCodes.SqlSyntaxError,
                "Syntax error in query.",
                "Incorrect syntax near 'FROM'.",
                "Review SQL.",
                sqlErrorNumber: 156,
                lineNumber: 7,
                suggestions: ["Fix SQL syntax"]);
        });
        Assert.Equal(ErrorCodes.SqlSyntaxError, error.GetProperty("errorCode").GetString());
        Assert.Equal(156, error.GetProperty("sqlErrorNumber").GetInt32());
        Assert.Equal(7, error.GetProperty("lineNumber").GetInt32());
        Assert.Equal("Fix SQL syntax", error.GetProperty("suggestions")[0].GetString());
        Assert.True(error.GetProperty("connectionContext").GetProperty("elapsedMs").GetInt64() >= 1);
    }

    [Fact]
    public void JsonResponse_GetSuccessPayloadLengthBytes_AccountsForTextContentEscaping()
    {
        var heavyEscapePayload = new { text = new string('"', 150_000) };

        var structuredOptions = CreateOptions(maxResultMb: 1, responseFormat: ResponseOptions.StructuredOnly);
        var contentJsonOptions = CreateOptions(maxResultMb: 1, responseFormat: ResponseOptions.ContentJson);
        var dualOptions = CreateOptions(maxResultMb: 1, responseFormat: ResponseOptions.Dual);

        var structuredBytes = ToolResponse.GetSuccessPayloadLengthBytes(heavyEscapePayload, structuredOptions, "sa");
        var contentJsonBytes = ToolResponse.GetSuccessPayloadLengthBytes(heavyEscapePayload, contentJsonOptions, "sa");
        var dualBytes = ToolResponse.GetSuccessPayloadLengthBytes(heavyEscapePayload, dualOptions, "sa");

        Assert.True(structuredBytes < 1024L * 1024L, $"Expected structured_only < 1MB, got {structuredBytes}");
        Assert.True(contentJsonBytes > 1024L * 1024L, $"Expected content_json > 1MB, got {contentJsonBytes}");
        Assert.True(dualBytes > contentJsonBytes, $"Expected dual ({dualBytes}) > content_json ({contentJsonBytes})");

        var structuredService = new SqlMetadataService(
            structuredOptions,
            new SqlConnectionFactory(structuredOptions, new V4ToolTestHost.MissingCredentialReader()),
            new ReadonlySqlGuard(structuredOptions), ToolResponse.GetSuccessPayloadLengthBytes);
        structuredService.EnsureQueryResultBudget(heavyEscapePayload);

        var contentJsonService = new SqlMetadataService(
            contentJsonOptions,
            new SqlConnectionFactory(contentJsonOptions, new V4ToolTestHost.MissingCredentialReader()),
            new ReadonlySqlGuard(contentJsonOptions), ToolResponse.GetSuccessPayloadLengthBytes);
        var contentEx = Assert.Throws<SqlMcpException>(() => contentJsonService.EnsureQueryResultBudget(heavyEscapePayload));
        Assert.Equal(ErrorCodes.ResultTooLarge, contentEx.ErrorCode);

        var dualService = new SqlMetadataService(
            dualOptions,
            new SqlConnectionFactory(dualOptions, new V4ToolTestHost.MissingCredentialReader()),
            new ReadonlySqlGuard(dualOptions), ToolResponse.GetSuccessPayloadLengthBytes);
        var dualEx = Assert.Throws<SqlMcpException>(() => dualService.EnsureQueryResultBudget(heavyEscapePayload));
        Assert.Equal(ErrorCodes.ResultTooLarge, dualEx.ErrorCode);
    }

    [Fact]
    public void QueryAndBatchResultBuilders_EmitDeduplicatedShapesWithTopLevelTruncationAndNullSections()
    {
        object[] cols = [new { name = "Id", sqlType = "int", isNullable = false }];
        Dictionary<string, object?>[] rows = [new(StringComparer.OrdinalIgnoreCase) { ["Id"] = 1 }];

        var queryResult = SqlMetadataService.BuildReadonlyQueryResult(
            cols,
            rows,
            truncated: true,
            cursor: null,
            nextCursor: "next",
            rowLimitTruncated: false,
            textValuesTruncated: 2,
            columnsWithTruncatedText: ["Note"],
            maxRows: 500,
            maxTextLength: 1000,
            maxResultMb: 5,
            estimatedBytes: 128,
            truncationReason: "maxTextLength",
            hint: "Use read_lob",
            sql: "SELECT Id FROM dbo.Items",
            requestParameters: null,
            parameterSummaries: [],
            elapsedMs: 4);

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(queryResult, JsonResponse.Options)))
        {
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("rowCount").GetInt32());
            Assert.True(root.GetProperty("truncated").GetBoolean());
            Assert.Equal(2, root.GetProperty("truncation").GetProperty("textValuesTruncated").GetInt32());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("resultInfo").GetProperty("sections").ValueKind);
        }

        var singleBatchResult = SqlMetadataService.BuildReadonlyBatchResult(
            cols,
            rows,
            [new { resultSetIndex = 0, columns = cols, rows, rowCount = 1 }],
            resultSetCount: 1,
            totalRowCount: 1,
            rowLimitTruncated: false,
            textValuesTruncated: 2,
            columnsWithTruncatedText: ["Note"],
            maxRowsPerResultSet: 500,
            maxRowsCap: 500,
            maxTextLength: 1000,
            maxResultMb: 5,
            estimatedBytes: 128,
            truncationReason: "maxTextLength",
            parameterSummaries: [],
            elapsedMs: 5);

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(singleBatchResult, JsonResponse.Options)))
        {
            var root = doc.RootElement;
            Assert.Equal(JsonValueKind.Array, root.GetProperty("columns").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("rows").ValueKind);
            Assert.Equal(1, root.GetProperty("rowCount").GetInt32());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("resultSets").ValueKind);
            Assert.True(root.GetProperty("truncated").GetBoolean());
            Assert.Equal(2, root.GetProperty("truncation").GetProperty("textValuesTruncated").GetInt32());
            Assert.Equal(1, root.GetProperty("truncation").GetProperty("resultSetCount").GetInt32());
            Assert.Equal("Note", root.GetProperty("truncation").GetProperty("columnsWithTruncatedText")[0].GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("resultInfo").GetProperty("sections").ValueKind);
        }

        var multiBatchResult = SqlMetadataService.BuildReadonlyBatchResult(
            cols,
            rows,
            [
                new { resultSetIndex = 0, columns = cols, rows, rowCount = 1 },
                new { resultSetIndex = 1, columns = cols, rows, rowCount = 1 }
            ],
            resultSetCount: 2,
            totalRowCount: 2,
            rowLimitTruncated: false,
            textValuesTruncated: 3,
            columnsWithTruncatedText: ["Body"],
            maxRowsPerResultSet: 500,
            maxRowsCap: 500,
            maxTextLength: 1000,
            maxResultMb: 5,
            estimatedBytes: 256,
            truncationReason: "maxTextLength",
            parameterSummaries: [],
            elapsedMs: 7);

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(multiBatchResult, JsonResponse.Options)))
        {
            var root = doc.RootElement;
            Assert.Equal(JsonValueKind.Null, root.GetProperty("columns").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("rows").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("rowCount").ValueKind);
            Assert.Equal(2, root.GetProperty("resultSets").GetArrayLength());
            Assert.Equal(2, root.GetProperty("resultSetCount").GetInt32());
            Assert.Equal(3, root.GetProperty("truncation").GetProperty("textValuesTruncated").GetInt32());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("resultInfo").GetProperty("sections").ValueKind);
        }
    }

    [Fact]
    public void ReadonlySqlGuard_BlocksLinkedServers_CrossDbScalarUdfs_AndUnlistedCrossDb_WhileAllowingXmlMethods()
    {
        var singleDbGuard = new ReadonlySqlGuard(CreateOptions(database: "MainDb", allowedDatabases: ["MainDb", "AltDb"], allowCrossDatabase: false));

        foreach (var blockedSql in new[]
        {
            "SELECT AltDb.dbo.ufn_Secret(1) AS x;",
            "SELECT AltDb..ufn_Secret(1) AS x;",
            "SELECT master.sys.fn_varbintohexstr(0x01) AS x;",
            "SELECT * FROM Srv.MainDb.dbo.Orders;",
            "SELECT Srv.MainDb.dbo.ufn_Secret(1) AS x;"
        })
        {
            var ex = Assert.Throws<SqlMcpException>(() => singleDbGuard.ValidateReadonlyQuery(blockedSql, "MainDb"));
            Assert.Equal(ErrorCodes.SqlGuardRejected, ex.ErrorCode);
        }

        var linkedEx = Assert.Throws<SqlMcpException>(() => singleDbGuard.ValidateReadonlyQuery("SELECT * FROM Srv.MainDb.dbo.Orders;", "MainDb"));
        Assert.DoesNotContain("当前库请去掉库名前缀", linkedEx.Hint, StringComparison.Ordinal);

        // XML column methods on aliased, bare, and two-part tables remain allowed.
        singleDbGuard.ValidateReadonlyQuery("SELECT t.XmlCol.value('(/Root/@id)[1]', 'int') FROM dbo.Orders AS t;");
        singleDbGuard.ValidateReadonlyQuery("SELECT dbo.Orders.XmlCol.value('(/Root/@id)[1]', 'int') FROM dbo.Orders;");
        singleDbGuard.ValidateReadonlyQuery("SELECT XmlCol.query('/Root/Item'), XmlCol.exist('/Root/Item') FROM dbo.Orders;");

        // Multi-DB instance with allowCrossDatabase=true allows only listed same-instance databases,
        // while blocking system DBs and 4-part linked-server names.
        var multiDbGuard = new ReadonlySqlGuard(CreateOptions(database: "MainDb", allowedDatabases: ["MainDb", "AltDb"], allowCrossDatabase: true));
        multiDbGuard.ValidateReadonlyQuery("SELECT * FROM AltDb.dbo.Orders;");
        multiDbGuard.ValidateReadonlyQuery("SELECT * FROM AltDb..Orders;");
        multiDbGuard.ValidateReadonlyQuery("SELECT AltDb.dbo.ufn_Calc(1);");
        Assert.Throws<SqlMcpException>(() => multiDbGuard.ValidateReadonlyQuery("SELECT * FROM AnalyticsDb.dbo.dw_snapshot_orders;"));
        Assert.Throws<SqlMcpException>(() => multiDbGuard.ValidateReadonlyQuery("SELECT AnalyticsDb.dbo.ufn_Calc(1);"));

        foreach (var blockedMultiSql in new[]
        {
            "SELECT * FROM Srv.AltDb.dbo.Orders;",
            "SELECT * FROM Srv.AnalyticsDb.dbo.Orders;",
            "SELECT * FROM Srv.master.dbo.spt_values;",
            "SELECT master.sys.fn_varbintohexstr(0x01);"
        })
        {
            var ex = Assert.Throws<SqlMcpException>(() => multiDbGuard.ValidateReadonlyQuery(blockedMultiSql, "MainDb"));
            Assert.Equal(ErrorCodes.SqlGuardRejected, ex.ErrorCode);
        }
    }

    [Fact]
    public async Task Round4_ModuleLimit_BuildIdentity_ReadLobOffset_AndTableScopedColumnSuggestions()
    {
        // 1. get_module_definition limit is null for full definitions, and clamped for sliced requests.
        Assert.Null(SqlMetadataService.GetModuleDefinitionEffectiveLimit("full", 500));
        Assert.Equal(500, SqlMetadataService.GetModuleDefinitionEffectiveLimit("line_range", 500));
        Assert.Equal(500, SqlMetadataService.GetModuleDefinitionEffectiveLimit("keyword", 500));
        Assert.Equal(5000, SqlMetadataService.GetModuleDefinitionEffectiveLimit("keywords", 9000));

        // 2. health_check build identification exposes startup assembly SHA-256 and informational version.
        var sha256 = HealthCheckService.GetLoadedAssemblySha256();
        Assert.NotNull(sha256);
        Assert.Equal(64, sha256!.Length);
        Assert.Equal(sha256.ToLowerInvariant(), sha256);
        Assert.False(string.IsNullOrWhiteSpace(HealthCheckService.GetInformationalVersion()));

        // 3. read_lob supports random-access offset and validates negative / cursor+offset conflicts.
        using (var reader = new StringReader("0123456789ABCDEFGHIJ"))
        {
            var scan = await LobValueCodec.ScanTextAsync(
                reader,
                offsetCharacters: 10,
                requestedSize: 5,
                maxUtf8Bytes: 1024,
                captureFullText: false);
            Assert.Equal(20, scan.TotalLengthCharacters);
            Assert.Equal(10, scan.Chunk.OffsetCharacters);
            Assert.Equal("ABCDE", scan.Chunk.Text);
            Assert.Equal(15, scan.Chunk.NextOffsetCharacters);
        }

        using var host = new V4ToolTestHost();
        var negativeOffset = await host.CallAsync("read_lob", """{"sql":"SELECT N'abc'","offset":-1}""", error: true);
        Assert.Equal(ErrorCodes.ConfigInvalid, negativeOffset.GetProperty("errorCode").GetString());

        var bothOffsetAndCursor = await host.CallAsync("read_lob",
            """{"sql":"SELECT N'abc'","offset":10,"cursor":"abc"}""", error: true);
        Assert.Equal(ErrorCodes.ConfigInvalid, bothOffsetAndCursor.GetProperty("errorCode").GetString());
        Assert.Equal(0, host.CredentialReads);

        var validOffset = await host.CallAsync("read_lob",
            """{"sql":"SELECT N'abc'","offset":2,"chunkSize":10}""", error: true);
        Assert.Equal(ErrorCodes.CredentialNotFound, validOffset.GetProperty("errorCode").GetString());
        Assert.Equal(1, host.CredentialReads);

        // 4. Error 207 column suggestions extract SQL table scope, strictly exclude unrelated tables, and inline compact columns on insufficient match.
        var refs = SqlMetadataService.ExtractReferencedObjectNames(
            """
            WITH cte AS (SELECT id FROM #tmp)
            SELECT A.id, A.publish_status
            FROM dbo.AppForm A
            INNER JOIN cte ON cte.id = A.id
            WHERE A.publish_status = 1;
            """);
        Assert.Equal([(null, "dbo", "AppForm")], refs);

        var ranked = SqlMetadataService.RankColumnSuggestions(
            "publish_status",
            [
                (null, "dbo", "UserSessions", "publish_status"),
                (null, "dbo", "UserSessions", "status"),
                (null, "dbo", "WorkOrders", "status"),
                (null, "dbo", "AppForm", "status"),
                (null, "dbo", "AppForm", "form_status"),
                (null, "dbo", "AppForm", "id")
            ],
            refs);
        Assert.True(ranked.Length >= 2);
        Assert.StartsWith("dbo.AppForm.", ranked[0], StringComparison.Ordinal);
        Assert.StartsWith("dbo.AppForm.", ranked[1], StringComparison.Ordinal);
        Assert.DoesNotContain("dbo.AppForm.id", ranked);
        Assert.DoesNotContain("dbo.UserSessions.status", ranked);
        Assert.DoesNotContain("dbo.UserSessions.publish_status", ranked);

        var noMatchOnRefTable = SqlMetadataService.RankColumnSuggestions(
            "publish_status",
            [
                (null, "dbo", "UserSessions", "publish_status"),
                (null, "dbo", "WorkOrders", "status"),
                (null, "dbo", "AppForm", "id"),
                (null, "dbo", "AppForm", "usable")
            ],
            refs);
        Assert.Equal(["dbo.AppForm columns (2): id, usable"], noMatchOnRefTable);
    }

    [Theory]
    [InlineData("get_query_store_summary", "{}", ErrorCodes.CredentialNotFound)]
    [InlineData("get_query_store_summary", """{"name":""}""", ErrorCodes.CredentialNotFound)]
    [InlineData("get_query_store_summary", """{"name":"sales.Orders"}""", ErrorCodes.CredentialNotFound)]
    [InlineData("get_query_store_summary", """{"includeAdhoc":false,"executionType":"aborted","snippetLength":80,"includeWaitStats":true}""", ErrorCodes.CredentialNotFound)]
    [InlineData("get_query_store_summary", """{"executionType":"bad"}""", ErrorCodes.ConfigInvalid)]
    [InlineData("get_query_store_summary", """{"name":"OtherDb.dbo.Orders"}""", ErrorCodes.ConfigInvalid)]
    [InlineData("get_query_store_plan", """{"planId":"123"}""", ErrorCodes.CredentialNotFound)]
    [InlineData("get_query_store_plan", """{"planId":"123","name":"MainDb.sales.Orders"}""", ErrorCodes.CredentialNotFound)]
    [InlineData("get_query_store_plan", """{"planId":"123","schema":"hr","name":"sales.Orders"}""", ErrorCodes.ConfigInvalid)]
    [InlineData("get_query_store_plan", """{"planId":"123","database":"OtherDb"}""", ErrorCodes.ConfigInvalid)]
    [InlineData("get_query_store_plan", """{"planId":"123","name":"[]"}""", ErrorCodes.ConfigInvalid)]
    public async Task QueryStore_ToolBindingHonorsScopeAndDatabasePolicy(string toolName, string arguments, string expected)
    {
        using var host = new V4ToolTestHost();
        var schema = host.Tools[toolName].ProtocolTool.InputSchema;
        var required = schema.GetProperty("required").EnumerateArray().Select(field => field.GetString()).ToArray();
        Assert.Contains("connection", required);
        Assert.Contains("database", required);
        Assert.DoesNotContain("name", required);
        Assert.Equal(toolName == "get_query_store_plan", required.Contains("planId"));

        var error = await host.CallAsync(toolName, arguments, error: true);
        Assert.Equal(expected, error.GetProperty("errorCode").GetString());
        Assert.Equal(expected == ErrorCodes.CredentialNotFound ? 1 : 0, host.CredentialReads);
    }

    [Theory]
    [InlineData(1, "pb_web_form")]
    [InlineData(3, "LogSource")]
    [InlineData(4, "LogSource")]
    [InlineData(5, "LogSource")]
    [InlineData(6, "LogSource")]
    [InlineData(7, "LogSource")]
    [InlineData(8, "LogSource")]
    [InlineData(9, "OtherTable")]
    public void Sql207_LocatesMultilineStatementAcrossBatchesAndExcludesCteAliases(int line, string table)
    {
        const string sql = """
            SELECT id FROM dbo.pb_web_form;
            GO
            WITH LogRows AS (
                SELECT id FROM dbo.LogSource
            )
            SELECT
                bad_column
            FROM LogRows;
            SELECT id FROM dbo.OtherTable;
            """;
        Assert.Equal([(null, "dbo", table)], SqlMetadataService.ExtractReferencedObjectNames(sql, line));
    }

    [Theory]
    [InlineData(3, "Updated")]
    [InlineData(4, "Inserted")]
    [InlineData(5, "Deleted")]
    [InlineData(8, "Selected")]
    public void Sql207_PrefersNestedStatementInsideIfBranch(int line, string table)
    {
        const string sql = """
            IF EXISTS (SELECT 1 FROM dbo.Flags)
            BEGIN
                UPDATE dbo.Updated SET bad = 1;
                INSERT INTO dbo.Inserted (bad) VALUES (1);
                DELETE FROM dbo.Deleted WHERE bad = 1;
            END
            ELSE
                SELECT bad FROM dbo.Selected;
            """;
        Assert.Equal([(null, "dbo", table)], SqlMetadataService.ExtractReferencedObjectNames(sql, line));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(100)]
    public void Sql207_NoMatchingStatementFallsBackToScript(int? line)
    {
        const string sql = "SELECT id FROM dbo.A;\n-- gap\nSELECT id FROM dbo.B;";
        Assert.Equal([(null, "dbo", "A"), (null, "dbo", "B")], SqlMetadataService.ExtractReferencedObjectNames(sql, line));
    }

    [Fact]
    public void Sql207_SharedLineCannotDisambiguateSiblingStatements()
    {
        const string sql = "SELECT id FROM dbo.A; SELECT missing_column FROM dbo.B;";
        Assert.Equal([(null, "dbo", "A"), (null, "dbo", "B")], SqlMetadataService.ExtractReferencedObjectNames(sql, 1));
    }

    [Fact]
    public void Sql207_IncludesFinalMultilineTokenAndKeepsCtesLocal()
    {
        const string sql = "WITH Logs AS (SELECT id FROM dbo.A) SELECT id FROM Logs;\n"
            + "SELECT missing FROM Logs WHERE message = N'first\nsecond'";
        Assert.Equal([(null, null, "Logs")], SqlMetadataService.ExtractReferencedObjectNames(sql, 3));
    }

    [Fact]
    public async Task Sql207_StatementLookupInlinesCompactTableWithoutLookingUpUnrelatedWideTables()
    {
        var sql = "SELECT * FROM dbo.pb_web_form;\nSELECT * FROM dbo.WideTable;\n"
            + new string('\n', 35) + "SELECT missing FROM dbo.smSysConfigLogs;";
        var requested = new List<string>();
        var suggestions = await SqlMetadataService.GetReferencedColumnSuggestionsAsync(
            ["missing"], sql, 38, "MainDb", CreateOptions(), batch =>
            {
                requested.AddRange(batch.Objects.Select(o => o.Name));
                return Task.FromResult(Enumerable.Range(1, 15)
                    .Select(i => ((string?)batch.Database, "dbo", "smSysConfigLogs", $"col{i}")).ToList());
            }, CancellationToken.None);
        Assert.Equal(["smSysConfigLogs"], requested);
        Assert.StartsWith("dbo.smSysConfigLogs columns (15):", Assert.Single(Assert.IsType<string[]>(suggestions)));
    }

    [Theory]
    [InlineData("SELECT bad FROM dbo.NoColumns;", 2)]
    [InlineData("SELECT bad FROM #temp;", 1)]
    [InlineData("SELECT bad FROM BlockedDb.dbo.Secret;", 1)]
    [InlineData("SELECT bad;", 1)]
    public async Task Sql207_FallsBackToAllowedScriptObjectsOnlyWhenStatementHasNoVisibleColumns(string statement, int expectedLookups)
    {
        var calls = 0;
        var suggestions = await SqlMetadataService.GetReferencedColumnSuggestionsAsync(
            ["bad"], "SELECT id FROM dbo.Visible;\n" + statement, 2, "MainDb", CreateOptions(), batch =>
            {
                Assert.Equal("MainDb", batch.Database);
                calls++;
                var rows = new List<(string?, string, string, string)>();
                if (batch.Objects.Any(o => o.Name == "Visible"))
                {
                    rows.Add(("MainDb", "dbo", "Visible", "id"));
                }
                return Task.FromResult(rows);
            }, CancellationToken.None);
        Assert.Equal(expectedLookups, calls);
        Assert.Contains("dbo.Visible columns (1): id", Assert.IsType<string[]>(suggestions));
    }

    [Fact]
    public void Sql207_ScopedSuggestions_FilterQueryByReferencedTables_AndNeverMixUnrelatedTables()
    {
        var (scopedSql, parameters) = SqlMetadataService.BuildReferencedObjectColumnsQuery(
            [
                ("dbo", "AppForm"),
                (null, "Orders")
            ]);

        Assert.DoesNotContain("TOP (5000)", scopedSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("(S.name = @refSchema0 AND O.name = @refObj0)", scopedSql, StringComparison.Ordinal);
        Assert.Contains("(O.name = @refObj1)", scopedSql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY S.name, O.name, C.column_id;", scopedSql, StringComparison.Ordinal);
        Assert.Equal(3, parameters.Count);
        Assert.Contains(parameters, p => p.ParameterName == "@refSchema0" && Equals(p.Value, "dbo"));
        Assert.Contains(parameters, p => p.ParameterName == "@refObj0" && Equals(p.Value, "AppForm"));
        Assert.Contains(parameters, p => p.ParameterName == "@refObj1" && Equals(p.Value, "Orders"));

        // Even an exact-name column (score 1.0 >= 0.85) from an unrelated table must never leak when referenced scope exists.
        var refs = SqlMetadataService.ExtractReferencedObjectNames("SELECT exact_col FROM dbo.TargetTable;");
        var suggestions = SqlMetadataService.RankColumnSuggestions(
            "exact_col",
            [
                (null, "dbo", "UnrelatedTable", "exact_col"),
                (null, "dbo", "TargetTable", "id"),
                (null, "dbo", "TargetTable", "caption")
            ],
            refs);

        Assert.DoesNotContain(suggestions, s => s.Contains("UnrelatedTable", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["dbo.TargetTable columns (2): id, caption"], suggestions);
    }

    [Fact]
    public void Sql207_MultiInvalidColumns_ExtractsAllDeduplicatedInOrder_AndCombinesSuggestionsWithInlineFallback()
    {
        var englishMessage = """
                             Invalid column name 'order_num'.
                             Invalid column name 'totally_missing'.
                             Invalid column name 'ORDER_NUM'.
                             Could not use view or function 'dbo.v_ignored' because of binding errors.
                             """;
        Assert.Equal(["order_num", "totally_missing"], SqlMetadataService.ExtractInvalidColumnNames(englishMessage));

        var chineseMessage = "列名 '单据状态' 无效。\r\n列名 '创建时间' 无效。\r\n列名 '单据状态' 无效。";
        Assert.Equal(["单据状态", "创建时间"], SqlMetadataService.ExtractInvalidColumnNames(chineseMessage));

        var fallbackMessage = "Unknown column 'alpha_col' and 'beta_col' and 'alpha_col'.";
        Assert.Equal(["alpha_col", "beta_col"], SqlMetadataService.ExtractInvalidColumnNames(fallbackMessage));

        var refs = SqlMetadataService.ExtractReferencedObjectNames("SELECT order_num, cust_code, totally_missing FROM dbo.Orders;");
        var rows = new (string? Database, string Schema, string ObjectName, string ColumnName)[]
        {
            (null, "dbo", "Orders", "id"),
            (null, "dbo", "Orders", "order_no"),
            (null, "dbo", "Orders", "customer_code"),
            (null, "dbo", "Orders", "usable"),
            (null, "dbo", "OtherOrders", "totally_missing")
        };

        // When every invalid column has a high-similarity match, return per-column suggestions without dumping full columns.
        var allMatched = SqlMetadataService.RankColumnSuggestions(["order_num", "cust_code"], rows, refs);
        Assert.Equal(2, allMatched.Length);
        Assert.Contains(allMatched, s => s.StartsWith("Invalid column 'order_num' ->", StringComparison.Ordinal) && s.Contains("dbo.Orders.order_no", StringComparison.Ordinal));
        Assert.Contains(allMatched, s => s.StartsWith("Invalid column 'cust_code' ->", StringComparison.Ordinal) && s.Contains("dbo.Orders.customer_code", StringComparison.Ordinal));
        Assert.DoesNotContain(allMatched, s => s.Contains("columns (", StringComparison.Ordinal));

        // When any invalid column misses a high-similarity match, keep matches for the others and inline real columns once.
        var partialMatch = SqlMetadataService.RankColumnSuggestions(["order_num", "totally_missing"], rows, refs);
        Assert.Contains(partialMatch, s => s.StartsWith("Invalid column 'order_num' ->", StringComparison.Ordinal) && s.Contains("dbo.Orders.order_no", StringComparison.Ordinal));
        Assert.Contains("dbo.Orders columns (4): id, order_no, customer_code, usable", partialMatch);
        Assert.DoesNotContain(partialMatch, s => s.Contains("OtherOrders", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Sql207_InlineColumns_Enforces60ColumnTableThreshold_MultiTableTotalCap_AndWideTableCountHint()
    {
        // Exactly 60 columns -> inline all real columns in order instead of returning Call describe_table.
        var exact60Rows = Enumerable.Range(1, SqlMetadataService.InlineTableColumnLimit)
            .Select(i => ((string?)null, "dbo", "Table60", $"col_{i}"))
            .ToArray();
        var exact60Suggestions = SqlMetadataService.RankColumnSuggestions(
            "nonexistent_xyz",
            exact60Rows,
            [(null, "dbo", "Table60")]);
        var exact60Inline = Assert.Single(exact60Suggestions);
        Assert.StartsWith("dbo.Table60 columns (60): col_1, col_2,", exact60Inline, StringComparison.Ordinal);
        Assert.EndsWith(", col_60", exact60Inline, StringComparison.Ordinal);
        Assert.DoesNotContain("Call describe_table", exact60Inline, StringComparison.OrdinalIgnoreCase);

        // 61 columns (> 60) -> preserve weak/similar candidate match and emit total column count + describe_table hint.
        var wide61Rows = new List<(string? Database, string Schema, string ObjectName, string ColumnName)>
        {
            (null, "dbo", "WideTable61", "id")
        };
        for (var i = 1; i <= 60; i++)
        {
            wide61Rows.Add((null, "dbo", "WideTable61", $"metric_{i}"));
        }

        // "user_id" vs "id" scores ~0.536 (>= 0.52 candidate, < 0.65 high-similarity).
        var wide61Suggestions = SqlMetadataService.RankColumnSuggestions(
            "user_id",
            wide61Rows,
            [(null, "dbo", "WideTable61")]);
        Assert.Contains("dbo.WideTable61.id", wide61Suggestions);
        Assert.Contains(
            "dbo.WideTable61 has 61 columns (> 60 inline limit); call describe_table for dbo.WideTable61 to inspect available columns.",
            wide61Suggestions);
        Assert.DoesNotContain(wide61Suggestions, s => s.Contains("metric_1,", StringComparison.Ordinal));

        // Multi-table total inline cap (120): 3 x 50-column tables inline first 2 (100 cols) and hint the 3rd.
        var multiTableRows = new List<(string? Database, string Schema, string ObjectName, string ColumnName)>();
        foreach (var table in new[] { "TableA", "TableB", "TableC" })
        {
            for (var i = 1; i <= 50; i++)
            {
                multiTableRows.Add((null, "dbo", table, $"{table}_col_{i}"));
            }
        }

        var multiTableSuggestions = SqlMetadataService.RankColumnSuggestions(
            "nonexistent_xyz",
            multiTableRows,
            [
                (null, "dbo", "TableA"),
                (null, "dbo", "TableB"),
                (null, "dbo", "TableC")
            ]);
        Assert.Contains(multiTableSuggestions, s => s.StartsWith("dbo.TableA columns (50):", StringComparison.Ordinal));
        Assert.Contains(multiTableSuggestions, s => s.StartsWith("dbo.TableB columns (50):", StringComparison.Ordinal));
        Assert.Contains(
            "dbo.TableC has 50 columns (exceeds 120 total inline column limit); call describe_table for dbo.TableC to inspect available columns.",
            multiTableSuggestions);
    }

    [Fact]
    public void Sql207_CrossDatabaseThreePartNames_ExtractsRespectsAllowedDatabases_AndFormatsDatabasePrefix()
    {
        var refs = SqlMetadataService.ExtractReferencedObjectNames(
            """
            WITH SyncTask AS (SELECT id FROM IntegrationDb.dbo.SyncTask)
            SELECT s.bad_a, l.bad_b, o.bad_c
            FROM SyncTask s
            INNER JOIN [AuditLogDb].[dbo].[ApiAudit] l ON s.id = l.task_id
            LEFT JOIN IntegrationDb..OmittedSchemaTbl x ON s.id = x.id
            INNER JOIN dbo.LocalOrders o ON s.id = o.id
            LEFT JOIN LinkedSrv.IntegrationDb.dbo.RemoteIgnored r ON s.id = r.id;
            """);
        Assert.Equal(
            [
                ("AuditLogDb", "dbo", "ApiAudit"),
                ("IntegrationDb", null, "OmittedSchemaTbl"),
                (null, "dbo", "LocalOrders"),
                ("IntegrationDb", "dbo", "SyncTask")
            ],
            refs);

        // Regex fallback path on malformed SQL also supports 3-part & omitted-schema names while skipping 4-part linked servers.
        var fallbackRefs = SqlMetadataService.ExtractReferencedObjectNames(
            "SELECT FROM IntegrationDb.dbo.SyncTask INNER JOIN [AuditLogDb]..[ApiAudit] ON JOIN LinkedSrv.IntegrationDb.dbo.RemoteIgnored");
        Assert.Equal(
            [
                ("IntegrationDb", "dbo", "SyncTask"),
                ("AuditLogDb", null, "ApiAudit")
            ],
            fallbackRefs);

        // Enforce allowedDatabases and allowSystemDatabases boundary when allowCrossDatabase=true.
        var crossDbOptions = CreateOptions(
            database: "AppDb",
            allowedDatabases: ["AppDb", "IntegrationDb", "AuditLogDb"],
            allowCrossDatabase: true);
        var scope = SqlMetadataService.ResolveReferencedObjectScope(
            [
                (null, "dbo", "LocalOrders"),
                ("IntegrationDb", "dbo", "SyncTask"),
                ("AuditLogDb", "dbo", "ApiAudit"),
                ("UnlistedDb", "dbo", "SecretTable"),
                ("master", "dbo", "spt_values")
            ],
            currentDatabase: "AppDb",
            crossDbOptions);

        Assert.Equal(["AppDb", "IntegrationDb", "AuditLogDb"], scope.AllowedBatches.Select(b => b.Database).ToArray());
        Assert.Equal(2, scope.SkippedNotes.Count);
        Assert.Contains(scope.SkippedNotes, n => n.Contains("UnlistedDb.dbo.SecretTable", StringComparison.Ordinal) && n.Contains("allowedDatabases", StringComparison.Ordinal));
        Assert.Contains(scope.SkippedNotes, n => n.Contains("master.dbo.spt_values", StringComparison.Ordinal) && n.Contains("allowSystemDatabases=false", StringComparison.Ordinal));

        // When allowCrossDatabase=false, same-DB 3-part is allowed while sibling DB is blocked.
        var singleDbOptions = CreateOptions(
            database: "AppDb",
            allowedDatabases: ["AppDb", "IntegrationDb"],
            allowCrossDatabase: false);
        var singleScope = SqlMetadataService.ResolveReferencedObjectScope(
            [
                ("AppDb", "dbo", "LocalOrders"),
                ("IntegrationDb", "dbo", "SyncTask")
            ],
            currentDatabase: "AppDb",
            singleDbOptions);
        Assert.Equal(["AppDb"], singleScope.AllowedBatches.Select(b => b.Database).ToArray());
        Assert.Contains(singleScope.SkippedNotes, n => n.Contains("IntegrationDb.dbo.SyncTask", StringComparison.Ordinal) && n.Contains("allowCrossDatabase=false", StringComparison.Ordinal));

        // Ranking keeps same-named tables isolated by database and prefixes cross-DB objects with Database.Schema.Object.
        var crossDbRanked = SqlMetadataService.RankColumnSuggestions(
            ["sync_stat", "unknown_col"],
            [
                ("AppDb", "dbo", "SyncTask", "sync_stat"),
                ("IntegrationDb", "dbo", "SyncTask", "id"),
                ("IntegrationDb", "dbo", "SyncTask", "sync_status"),
                ("AuditLogDb", "dbo", "ApiAudit", "log_id"),
                ("AuditLogDb", "dbo", "ApiAudit", "trace_key")
            ],
            [
                ("IntegrationDb", "dbo", "SyncTask"),
                ("AuditLogDb", "dbo", "ApiAudit")
            ],
            currentDatabase: "AppDb",
            skippedNotes: scope.SkippedNotes);

        Assert.Equal("Invalid column 'sync_stat' -> IntegrationDb.dbo.SyncTask.sync_status", crossDbRanked[0]);
        Assert.DoesNotContain(crossDbRanked, s => s.EndsWith(".sync_stat", StringComparison.Ordinal));
        Assert.Contains("IntegrationDb.dbo.SyncTask columns (2): id, sync_status", crossDbRanked);
        Assert.Contains("AuditLogDb.dbo.ApiAudit columns (2): log_id, trace_key", crossDbRanked);
        Assert.Contains(crossDbRanked, s => s.Contains("UnlistedDb.dbo.SecretTable", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(18456, "login_rejected", "登录")]
    [InlineData(4060, "database_unavailable", "数据库")]
    [InlineData(10061, "network", "VPN")]
    [InlineData(-2, "connect_timeout", "超时")]
    [InlineData(258, "connect_timeout", "超时")]
    [InlineData(0, "unknown", "不足")]
    public async Task ConnectionOpenErrorsRetainCauseAndNumberInToolResults(int number, string reason, string expected)
    {
        using var host = new V4ToolTestHost();
        var root = await host.CallAsync("test_connection", "{}", error: true, terminal: (_, _) =>
            throw SqlConnectionFailure.Create([number], new Exception("synthetic-private-detail")));
        Assert.Equal(ErrorCodes.SqlConnectionFailed, root.GetProperty("errorCode").GetString());
        Assert.Equal(number, root.GetProperty("sqlErrorNumber").GetInt32());
        Assert.Equal("connection_open", root.GetProperty("errorDetails").GetProperty("stage").GetString());
        Assert.Equal(reason, root.GetProperty("errorDetails").GetProperty("reason").GetString());
        var hint = root.GetProperty("hint").GetString();
        Assert.Contains("Stop retrying", hint, StringComparison.Ordinal);
        Assert.Contains(expected, hint, StringComparison.Ordinal);
        Assert.Contains(expected, root.GetProperty("suggestions")[0].GetString());
        Assert.DoesNotContain("synthetic-private-detail", root.GetRawText());
        if (reason != "network") Assert.DoesNotContain("VPN", root.GetRawText());
    }

    [Fact]
    public async Task Options_ResolveOptionalQualifiedObject_HandlesOmittedSchema_BracketedDots_FourPartRejection_AndRegexFindUsage()
    {
        var options = CreateOptions(database: "MainDb", allowedDatabases: ["MainDb", "AltDb"]);

        Assert.Equal(("AltDb", "dbo", "Orders"), options.ResolveOptionalQualifiedObject(null, "dbo", "AltDb..Orders", "MainDb"));
        Assert.Equal(("AltDb", "dbo", "Orders"), options.ResolveQualifiedObject(null, null, "AltDb..Orders", "dbo", "MainDb"));
        Assert.Equal(("MainDb", "dbo", "My.Table"), options.ResolveOptionalQualifiedObject(null, "dbo", "dbo.[My.Table]", "MainDb"));
        Assert.Equal(("MainDb", "dbo", "My]Table"), options.ResolveOptionalQualifiedObject(null, "dbo", "[My]]Table]", "MainDb"));

        foreach (var malformed in new[] { "Srv.AltDb.dbo.Orders", ".Orders", "dbo.", "..Orders", "[unclosed.Orders" })
        {
            var ex = Assert.Throws<SqlMcpException>(() => options.ResolveOptionalQualifiedObject(null, "dbo", malformed, "MainDb"));
            Assert.Equal(ErrorCodes.ConfigInvalid, ex.ErrorCode);
        }

        var badSchemaEx = Assert.Throws<SqlMcpException>(() => options.ResolveOptionalQualifiedObject(null, "a.b.c", "Orders", "MainDb"));
        Assert.Equal(ErrorCodes.ConfigInvalid, badSchemaEx.ErrorCode);

        // find_usage in regex/exact_text/contains mode must not parse pattern dots/brackets as object qualifiers.
        using var host = new V4ToolTestHost();
        var error = await host.CallAsync("find_usage",
            """{"name":"EXEC\\s+dbo\\.[a-z0-9_]+","matchMode":"regex"}""", error: true);
        Assert.Equal(ErrorCodes.CredentialNotFound, error.GetProperty("errorCode").GetString());
        Assert.True(host.CredentialReads > 0); // Dependencies, columns and modules are searched in parallel.
    }

    [Theory]
    [InlineData("describe_table", """{"name":"dbo.Orders","database":null}""", "database")]
    [InlineData("batch_metadata", """{"requests":[{"operation":"describe_table","name":"Orders"}],"database":null}""", "database")]
    [InlineData("batch_metadata", """{"requests":[{}]}""", "requests[0].operation")]
    [InlineData("batch_metadata", """{"requests":[null]}""", "requests[0]")]
    [InlineData("verify_deployment_set", """{"modules":[null]}""", "modules[0]")]
    [InlineData("verify_deployment_set", """{"modules":[{"name":null,"filePath":null}]}""", "modules[0].name", "modules[0].filePath")]
    [InlineData("replace_report_payload_fragment",
        """{"originalReportStringBase64":"YQ==","originalFragmentBase64":"Yg==","replacementFragmentBase64":"Yw==","patchTarget":{"schema":null,"table":"T","keyColumn":"Id","keyValue":"1","keySqlType":"int","reportColumn":"R","reportColumnSqlType":"nvarchar"}}""",
        "patchTarget.schema")]
    public async Task Filter_RejectsNullArrayElementsAndMissingRequiredFields(
        string tool, string arguments, params string[] fields)
    {
        using var host = new V4ToolTestHost();
        var error = await host.CallAsync(tool, arguments, error: true, databaseTarget: tool != "replace_report_payload_fragment");
        Assert.Equal(ErrorCodes.ConfigInvalid, error.GetProperty("errorCode").GetString());
        var details = error.GetProperty("errorDetails");
        Assert.Empty(details.GetProperty("unknownParameters").EnumerateArray());
        var missing = details.GetProperty("missingParameters").EnumerateArray().Select(e => e.GetString());
        Assert.Equal(fields.Order(), missing.Order());
        Assert.Equal(0, host.CredentialReads);
    }

    [Fact]
    public async Task VerifyDeploymentSet_PreflightsSchemaConflictsAndIsolatesLocalFileErrors()
    {
        using var host = new V4ToolTestHost();
        var missingFile = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sql");
        var missing = new { name = "sales.P_Missing", filePath = missingFile };
        var conflict = new { name = "sales.P_Conflict", schema = "hr", filePath = missingFile };
        var error = await host.CallAsync("verify_deployment_set",
            JsonSerializer.Serialize(new { modules = new object[] { missing, conflict } }), error: true);
        Assert.Equal(ErrorCodes.ConfigInvalid, error.GetProperty("errorCode").GetString());
        Assert.Contains("modules[1]: Conflicting schema", error.GetProperty("message").GetString());
        Assert.False(error.TryGetProperty("items", out _));

        var invalid = new { name = "sales.P_Invalid", filePath = "relative.sql" };
        var result = await host.CallAsync("verify_deployment_set",
            JsonSerializer.Serialize(new { modules = new[] { missing, invalid } }));
        var items = result.GetProperty("items");
        Assert.All(items.EnumerateArray(), item => Assert.Equal("module", item.GetProperty("kind").GetString()));
        AssertModuleErrors(items);
        Assert.Equal(0, host.CredentialReads);
    }

    [Fact]
    public async Task ModuleComparison_IsolatesSchemaConflictsAndNormalizesMissingFileNames()
    {
        using var host = new V4ToolTestHost();
        var missingFile = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sql");
        // VerifyDeploymentSet preflights all targets. Its comparison service still isolates item errors.
        var metadata = host.Runtime.Current.Lookup("lab", "MainDb").Metadata;
        var result = await metadata.Validation.CompareModulesToFilesAsync(
            [new("sales.P_Missing", missingFile), new("sales.P_Conflict", missingFile, "hr")],
            diffMode: null, onlyMismatches: false, includeDiff: null, maxTotalTokens: null, fields: null, cancellationToken: default);
        var response = JsonSerializer.SerializeToElement(result, JsonResponse.Options);
        AssertModuleErrors(response.GetProperty("items"));
        Assert.Equal(0, host.CredentialReads);
    }

    private static void AssertModuleErrors(JsonElement items)
    {
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal("sales", items[0].GetProperty("schema").GetString());
        Assert.Equal("P_Missing", items[0].GetProperty("name").GetString());
        Assert.Equal("local_missing", items[0].GetProperty("status").GetString());
        Assert.Equal(ErrorCodes.LocalMissing, items[0].GetProperty("errorCode").GetString());
        Assert.Equal("local_invalid", items[1].GetProperty("status").GetString());
        Assert.Equal(ErrorCodes.ConfigInvalid, items[1].GetProperty("errorCode").GetString());
    }

    private static SqlServerMcpOptions CreateOptions(
        string database = "MainDb",
        string[]? allowedDatabases = null,
        bool allowCrossDatabase = false,
        int maxResultMb = 5,
        string responseFormat = ResponseOptions.ContentJson)
    {
        return new SqlServerMcpOptions
        {
            Server = "lab.invalid",
            Database = database,
            AllowedDatabases = allowedDatabases ?? [database],
            CredentialTarget = "missing-cred",
            Security = new SecurityOptions
            {
                AllowCrossDatabase = allowCrossDatabase
            },
            Limits = new LimitOptions
            {
                MaxResultMb = maxResultMb
            },
            Response = new ResponseOptions
            {
                Format = responseFormat
            }
        };
    }
}
