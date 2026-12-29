using ModelContextProtocol.Protocol;
using System.Data;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Features;
using SqlServerMcp.Features.QueryStore;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class QueryStoreTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-11T10:00:00+08:00");

    [Fact]
    public void Request_DefaultsToBoundedUtcWindow()
    {
        var request = QueryStoreService.BuildQueryStoreRequest("dbo", "SampleProcedure", null, null, null, null, Now);
        Assert.Equal(Now.ToUniversalTime(), request.Until);
        Assert.Equal(TimeSpan.FromHours(24), request.Until - request.Since);
        Assert.Equal(TimeSpan.Zero, request.Since.Offset);
        Assert.Equal(10, request.Limit);
        Assert.Equal("object", request.Scope);
        Assert.Equal("dbo", request.Schema);
        Assert.Equal("SampleProcedure", request.Name);
        Assert.Equal("total_duration", request.SortBy);
        Assert.Equal(240, request.SnippetLength);
        Assert.Null(request.ExecutionType);
        Assert.False(request.IncludeWaitStats);
    }

    [Fact]
    public void Request_RejectsDefaultWindowUnderflow()
    {
        var error = Assert.Throws<SqlMcpException>(() => QueryStoreService.BuildQueryStoreRequest(
            "dbo", "SampleProcedure", null, "0001-01-01T00:00:00Z", null, null, Now));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
    }

    [Fact]
    public void Request_ComputesEarlyDateWindowInUtcBeforeSubtracting()
    {
        var request = QueryStoreService.BuildQueryStoreRequest(
            "dbo", "SampleProcedure", null, "0001-01-01T12:00:00-14:00", null, null, Now);
        Assert.Equal(TimeSpan.FromHours(24), request.Until - request.Since);
        Assert.Equal(TimeSpan.Zero, request.Until.Offset);
    }

    [Fact]
    public void QueryBudget_CountsEscapingAndJsonStructure()
    {
        var options = Options();
        options.Limits.MaxResultMb = 1;
        var factory = new SqlConnectionFactory(options, new RejectCredentials());
        var service = new SqlMetadataService(options, factory,
            new ReadonlySqlGuard(options), ToolResponse.GetSuccessPayloadLengthBytes);
        service.EnsureQueryResultBudget(new { rows = new[] { new { value = "small" } } });
        // Raw UTF-8 is below 1 MiB, but JSON must escape each newline.
        var error = Assert.Throws<SqlMcpException>(() => service.EnsureQueryResultBudget(
            new { rows = new[] { new { value = new string('\n', 600_000) } } }));
        Assert.Equal(ErrorCodes.ResultTooLarge, error.ErrorCode);
        Assert.Equal(0, factory.CredentialReadCount);
    }

    [Fact]
    public void QueryBudget_AlignsWithResponseFormatMultiplier()
    {
        var mediumPayload = new { rows = new[] { new { value = new string('x', 600_000) } } };

        var contentOptions = Options();
        contentOptions.Limits.MaxResultMb = 1;
        contentOptions.Response.Format = ResponseOptions.ContentJson;
        var contentService = new SqlMetadataService(contentOptions,
            new SqlConnectionFactory(contentOptions, new RejectCredentials()),
            new ReadonlySqlGuard(contentOptions), ToolResponse.GetSuccessPayloadLengthBytes);
        contentService.EnsureQueryResultBudget(mediumPayload);

        var structuredOptions = Options();
        structuredOptions.Limits.MaxResultMb = 1;
        structuredOptions.Response.Format = ResponseOptions.StructuredOnly;
        var structuredService = new SqlMetadataService(structuredOptions,
            new SqlConnectionFactory(structuredOptions, new RejectCredentials()),
            new ReadonlySqlGuard(structuredOptions), ToolResponse.GetSuccessPayloadLengthBytes);
        structuredService.EnsureQueryResultBudget(mediumPayload);

        var dualOptions = Options();
        dualOptions.Limits.MaxResultMb = 1;
        dualOptions.Response.Format = ResponseOptions.Dual;
        var dualService = new SqlMetadataService(dualOptions,
            new SqlConnectionFactory(dualOptions, new RejectCredentials()),
            new ReadonlySqlGuard(dualOptions), ToolResponse.GetSuccessPayloadLengthBytes);
        var dualError = Assert.Throws<SqlMcpException>(() => dualService.EnsureQueryResultBudget(mediumPayload));
        Assert.Equal(ErrorCodes.ResultTooLarge, dualError.ErrorCode);
    }

    [Theory]
    [InlineData("2026-10-10")]
    [InlineData("2026-10-10T00:00:00")]
    [InlineData("2026-13-01T00:00:00Z")]
    [InlineData("2026-10-10T00:00:00+25:00")]
    public void Request_RejectsAmbiguousOrInvalidTime(string since)
    {
        Assert.Throws<SqlMcpException>(() => QueryStoreService.BuildQueryStoreRequest(
            "dbo", "SampleProcedure", since, null, null, null, Now));
    }

    [Theory]
    [InlineData("2026-10-11T03:00:00Z", "2026-10-11T02:00:00Z")]
    [InlineData("2026-10-11T02:00:00Z", "2026-10-11T02:00:00Z")]
    [InlineData("2026-08-01T00:00:00Z", "2026-10-11T02:00:00Z")]
    public void Request_RejectsReversedEmptyOrWideWindow(string since, string until)
    {
        Assert.Throws<SqlMcpException>(() => QueryStoreService.BuildQueryStoreRequest(
            "dbo", "SampleProcedure", since, until, null, null, Now));
    }

    [Theory]
    [InlineData("total_duration")]
    [InlineData("avg_duration")]
    [InlineData("cpu")]
    [InlineData("logical_reads")]
    [InlineData("max_duration")]
    [InlineData("logical_writes")]
    [InlineData("log_bytes_used")]
    [InlineData("memory")]
    [InlineData("executions")]
    public void GeneratedQueries_ObeyStrictReadonlyPolicy(string sort)
    {
        var guard = new ReadonlySqlGuard(Options());
        guard.ValidateReadonlyQuery(QueryStoreService.BuildQueryStoreSummarySql(sort));
        guard.ValidateReadonlyQuery(QueryStoreService.QueryStorePlanSql);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Request_OmittedObjectDefaultsToDatabaseIncludingAdHoc(string? name)
    {
        var request = QueryStoreService.BuildQueryStoreRequest("dbo", name, null, null, null, null, Now);
        Assert.Equal("database", request.Scope);
        Assert.Null(request.Name);
        Assert.Null(request.Schema);
        Assert.True(request.IncludeAdhoc);
    }

    [Theory]
    [InlineData("all", null, int.MinValue, 80)]
    [InlineData("REGULAR", 0, 1025, 1024)]
    [InlineData("aborted", 3, 100, 100)]
    [InlineData("exception", 4, 0, 80)]
    public void Request_NormalizesFiltersAndBoundsSnippets(string type, int? code, int length, int expectedLength)
    {
        var request = QueryStoreService.BuildQueryStoreRequest("dbo", null, null, null, 50, "MAX_DURATION", Now,
            includeAdhoc: false, executionType: type, snippetLength: length, includeWaitStats: true);
        Assert.Equal("max_duration", request.SortBy);
        Assert.Equal(code, request.ExecutionType);
        Assert.Equal(expectedLength, request.SnippetLength);
        Assert.False(request.IncludeAdhoc);
        Assert.True(request.IncludeWaitStats);
    }

    [Theory]
    [InlineData("max_duration", "max_duration_ms")]
    [InlineData("logical_writes", "total_logical_writes_pages")]
    [InlineData("log_bytes_used", "total_log_bytes_used_mb")]
    public void DatabaseSql_NarrowsIntervalsBeforeAggregationAndLoadsTextOnlyAfterTopN(string sort, string column)
    {
        var sql = QueryStoreService.BuildQueryStoreSummarySql(sort, databaseWide: true);
        new ReadonlySqlGuard(Options()).ValidateReadonlyQuery(sql);
        Assert.StartsWith("WITH intervals AS", sql);
        Assert.Contains("WHERE start_time < @until AND end_time > @since", sql);
        Assert.Contains("JOIN sys.query_store_runtime_stats R ON R.runtime_stats_interval_id = I.runtime_stats_interval_id", sql);
        Assert.DoesNotContain("@objectId", sql);
        Assert.DoesNotContain("Q.object_id <> 0", sql);
        Assert.DoesNotContain("@executionType", sql);
        Assert.Contains("OBJECT_NAME(Q.object_id)", sql);
        Assert.Contains("OBJECT_SCHEMA_NAME(Q.object_id)", sql);
        Assert.Contains("SUM(R.avg_logical_io_writes*R.count_executions)", sql);
        Assert.Contains("SUM(R.avg_log_bytes_used*R.count_executions)/1048576.0", sql);
        Assert.Contains($"ORDER BY {column} DESC", sql);
        Assert.Contains("SELECT TOP (@take)", sql);
        Assert.True(sql.IndexOf("TOP (@take)", StringComparison.Ordinal) < sql.IndexOf("LEFT(T.query_sql_text, @snippetLen)", StringComparison.Ordinal));
        Assert.Contains("DATALENGTH(T.query_sql_text)", sql);
        Assert.DoesNotContain("query_plan", sql);
    }

    [Fact]
    public void Sql2016_OmitsUnsupportedColumnsAndRejectsLogSort()
    {
        var sql = QueryStoreService.BuildQueryStoreSummarySql("logical_writes", majorVersion: 13);
        new ReadonlySqlGuard(Options()).ValidateReadonlyQuery(sql);
        Assert.DoesNotContain("R.avg_log_bytes_used", sql);
        Assert.Contains("total_log_bytes_used_mb=CAST(NULL AS FLOAT)", sql);
        Assert.Contains("avg_log_bytes_used_mb=CAST(NULL AS FLOAT)", sql);
        Assert.Contains("avg_logical_writes_pages", sql);
        var error = Assert.Throws<SqlMcpException>(() => QueryStoreService.BuildQueryStoreSummarySql("log_bytes_used", 13));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
        Assert.Contains("2017", error.Message);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void SummaryAndWaitSql_ShareWindowScopeAndExecutionFilters(bool databaseWide, bool includeAdhoc)
    {
        var summary = QueryStoreService.BuildQueryStoreSummarySql("cpu", 14, databaseWide, includeAdhoc, 3);
        var request = QueryStoreService.BuildQueryStoreRequest("dbo", databaseWide ? null : "Orders", null, null,
            null, "cpu", Now, includeAdhoc, "aborted", includeWaitStats: true);
        var waits = QueryStoreService.BuildQueryStoreWaitStatsSql(request, 14);
        Assert.NotNull(waits);
        foreach (var sql in new[] { summary, waits })
        {
            new ReadonlySqlGuard(Options()).ValidateReadonlyQuery(sql);
            Assert.StartsWith("WITH intervals AS", sql);
            Assert.Contains("WHERE start_time < @until AND end_time > @since", sql);
            Assert.Equal(!databaseWide, sql.Contains("Q.object_id = @objectId", StringComparison.Ordinal));
            Assert.Equal(databaseWide && !includeAdhoc, sql.Contains("Q.object_id <> 0", StringComparison.Ordinal));
            Assert.Contains("execution_type = @executionType", sql);
        }
        Assert.Contains("JOIN sys.query_store_wait_stats W ON W.runtime_stats_interval_id = I.runtime_stats_interval_id", waits);
        Assert.Contains("TOP (@waitTake)", waits);
        Assert.Contains("ORDER BY total_wait_time_ms DESC", waits);
        Assert.Contains("SUM(W.total_ms)", waits);
        Assert.Contains("SUM(E.execution_count)", waits);
        Assert.Contains("MAX(W.max_ms)", waits);
    }

    [Fact]
    public void WaitStats_RequiresOptInAndSql2017()
    {
        var request = QueryStoreService.BuildQueryStoreRequest("dbo", null, null, null, null, null, Now);
        Assert.Null(QueryStoreService.BuildQueryStoreWaitStatsSql(request, 16));
        var enabled = request with { IncludeWaitStats = true };
        Assert.Null(QueryStoreService.BuildQueryStoreWaitStatsSql(enabled, 13));
        var sql = QueryStoreService.BuildQueryStoreWaitStatsSql(enabled, 14);
        Assert.NotNull(sql);
        Assert.DoesNotContain("@executionType", sql);
        Assert.DoesNotContain("@objectId", sql);
        new ReadonlySqlGuard(Options()).ValidateReadonlyQuery(sql);
    }

    [Theory]
    [InlineData(0L, false)]
    [InlineData(123L, true)]
    public void SummaryRow_MapsCatalogTypesAndUnicodeTruncation(long objectId, bool truncated)
    {
        var request = QueryStoreService.BuildQueryStoreRequest("dbo", null, null, null, null, null, Now, snippetLength: 80);
        var snippet = new string('a', 79) + char.ConvertFromUtf32(0x1F642);
        using var table = new DataTable();
        table.Columns.Add("query_id", typeof(long));
        table.Columns.Add("plan_id", typeof(long));
        table.Columns.Add("execution_type", typeof(byte));
        table.Columns.Add("execution_type_desc", typeof(string));
        table.Columns.Add("execution_count", typeof(long));
        for (var i = 5; i <= 13; i++)
        {
            table.Columns.Add($"metric{i}", typeof(double));
        }
        for (var i = 14; i <= 17; i++)
        {
            table.Columns.Add($"time{i}", typeof(DateTimeOffset));
        }
        table.Columns.Add("total_logical_writes_pages", typeof(double));
        table.Columns.Add("avg_logical_writes_pages", typeof(double));
        table.Columns.Add("total_log_bytes_used_mb", typeof(double));
        table.Columns.Add("avg_log_bytes_used_mb", typeof(double));
        table.Columns.Add("object_id", typeof(long));
        table.Columns.Add("object_name", typeof(string));
        table.Columns.Add("schema_name", typeof(string));
        table.Columns.Add("query_text_snippet", typeof(string));
        table.Columns.Add("query_text_bytes", typeof(long));
        table.Rows.Add(12L, long.MaxValue, (byte)0, "Regular", 2L, 1, 2, 3, 4, 5, 6, 7, 8, 9,
            Now, Now, Now, Now, 16, 8, DBNull.Value, DBNull.Value, objectId,
            objectId == 0 ? DBNull.Value : "Orders", objectId == 0 ? DBNull.Value : "sales",
            snippet, 2L * snippet.Length + (truncated ? 2 : 0));

        using var reader = table.CreateDataReader();
        Assert.True(reader.Read());
        var item = JsonSerializer.SerializeToElement(
            QueryStoreService.ReadQueryStoreSummaryItem(reader, request, "mirror", "SampleDb"), JsonResponse.Options);
        Assert.Equal(objectId, item.GetProperty("objectId").GetInt64());
        Assert.Equal(objectId == 0, item.GetProperty("isAdhoc").GetBoolean());
        Assert.Equal(16, item.GetProperty("totalLogicalWritesPages").GetDouble());
        Assert.Equal(8, item.GetProperty("avgLogicalWritesPages").GetDouble());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("totalLogBytesUsedMb").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("avgLogBytesUsedMb").ValueKind);
        Assert.Equal(truncated, item.GetProperty("queryTextTruncated").GetBoolean());
        var args = item.GetProperty("nextRequest").GetProperty("arguments");
        Assert.Equal(objectId != 0, args.TryGetProperty("name", out _));
        Assert.Equal("mirror", args.GetProperty("connection").GetString());
        Assert.Equal("9223372036854775807", args.GetProperty("planId").GetString());
    }

    [Fact]
    public void PlanSql_RestrictsOwnershipOnlyForObjectRequestsAndBoundsXml()
    {
        var sql = QueryStoreService.QueryStorePlanByIdSql;
        new ReadonlySqlGuard(Options()).ValidateReadonlyQuery(sql);
        Assert.Contains("WHERE P.plan_id = @planId;", sql);
        Assert.DoesNotContain("@objectId", sql);
        Assert.Contains("OBJECT_NAME(Q.object_id)", sql);
        Assert.Contains("DATALENGTH(P.query_plan)<=@maxPlanBytes", sql);
        Assert.Contains("WHERE P.plan_id = @planId AND Q.object_id = @objectId;", QueryStoreService.QueryStorePlanSql);
    }

    [Theory]
    [InlineData(0, "dbo", "Ignored", false)]
    [InlineData(12, "sales", "Orders", true)]
    [InlineData(13, "a.b", "Orders]2026", true)]
    [InlineData(14, null, null, false)]
    public void NextRequest_PreservesDatabaseAndBigintAndOmitsUnavailableObject(int id, string? schema, string? name, bool named)
    {
        var next = JsonSerializer.SerializeToElement(
            QueryStoreService.BuildQueryStorePlanRequest("mirror", "SampleDb", long.MaxValue, id, schema, name), JsonResponse.Options);
        Assert.Equal("get_query_store_plan", next.GetProperty("tool").GetString());
        var args = next.GetProperty("arguments");
        Assert.Equal("SampleDb", args.GetProperty("database").GetString());
        Assert.Equal("mirror", args.GetProperty("connection").GetString());
        Assert.Equal("9223372036854775807", args.GetProperty("planId").GetString());
        Assert.Equal(named, args.TryGetProperty("name", out var objectName));
        Assert.Equal(named, args.TryGetProperty("schema", out var objectSchema));
        if (named)
        {
            var resolved = Options().ResolveQualifiedObject("SampleDb", objectSchema.GetString(), objectName.GetString()!);
            Assert.Equal(schema, resolved.Schema);
            Assert.Equal(name, resolved.Name);
        }
    }

    [Fact]
    public void Sort_CannotInjectSql()
    {
        Assert.Throws<SqlMcpException>(() => QueryStoreService.BuildQueryStoreSummarySql("cpu; DROP TABLE dbo.Sample"));
    }

    [Fact]
    public async Task InvalidRequests_NeverReadCredentials()
    {
        var options = Options();
        var factory = new SqlConnectionFactory(options, new RejectCredentials());
        var service = new SqlMetadataService(options, factory,
            new ReadonlySqlGuard(options), ToolResponse.GetSuccessPayloadLengthBytes);
        foreach (var planId in new[] { "0", "-1", "1; SELECT 1", "9223372036854775808", "1e2" })
        {
            var error = await Assert.ThrowsAsync<SqlMcpException>(() => service.QueryStore.GetQueryStorePlanAsync(
                "dbo", "SampleProcedure", planId, false, CancellationToken.None));
            Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
        }
        await Assert.ThrowsAsync<SqlMcpException>(() => service.QueryStore.GetQueryStoreSummaryAsync(
            "dbo", "SampleProcedure", null, null, 51, null, CancellationToken.None));
        await Assert.ThrowsAsync<SqlMcpException>(() => service.QueryStore.GetQueryStoreSummaryAsync(
            "dbo", "invalid\0name", null, null, null, null, CancellationToken.None));
        var badType = await Assert.ThrowsAsync<SqlMcpException>(() => service.QueryStore.GetQueryStoreSummaryAsync(
            "dbo", null, null, null, null, null, CancellationToken.None, executionType: "aborted; SELECT 1"));
        Assert.Equal(ErrorCodes.ConfigInvalid, badType.ErrorCode);
        Assert.Equal(0, factory.CredentialReadCount);
    }

    [Theory]
    [InlineData(9007199254740991L, JsonValueKind.Number)]
    [InlineData(9007199254740992L, JsonValueKind.String)]
    [InlineData(-9007199254740991L, JsonValueKind.Number)]
    [InlineData(-9007199254740992L, JsonValueKind.String)]
    [InlineData(long.MaxValue, JsonValueKind.String)]
    [InlineData(long.MinValue, JsonValueKind.String)]
    public void TextResults_PreserveBigintBeyondJavascriptPrecision(long id, JsonValueKind kind)
    {
        var result = ToolResponse.SuccessResult("probe", new { rows = new[] { new { id } } }, Options(), null, 1);
        Assert.Null(result.StructuredContent);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        using var json = JsonDocument.Parse(text.Text);
        var value = json.RootElement.GetProperty("rows")[0].GetProperty("id");
        Assert.Equal(kind, value.ValueKind);
        Assert.Equal(id, JsonSerializer.Deserialize<long>(value.GetRawText(), JsonResponse.Options));
    }

    private static SqlServerMcpOptions Options() => new()
    {
        Server = "localhost",
        Database = "SampleDb",
        CredentialTarget = "fake",
        Security = new SecurityOptions { AllowDmvQueries = false, AllowServerLevelDmv = false, AllowCrossDatabase = false }
    };

    private sealed class RejectCredentials : IWindowsCredentialReader
    {
        public WindowsCredential ReadGenericCredential(string target) => throw new InvalidOperationException("Unexpected credential access.");
    }
}
