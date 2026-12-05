using ModelContextProtocol.Protocol;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class QueryStoreTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-11T10:00:00+08:00");

    [Fact]
    public void Request_DefaultsToBoundedUtcWindow()
    {
        var request = SqlMetadataService.BuildQueryStoreRequest("dbo", "SampleProcedure", null, null, null, null, Now);
        Assert.Equal(Now.ToUniversalTime(), request.Until);
        Assert.Equal(TimeSpan.FromHours(24), request.Until - request.Since);
        Assert.Equal(TimeSpan.Zero, request.Since.Offset);
        Assert.Equal(10, request.Limit);
    }

    [Fact]
    public void Request_RejectsDefaultWindowUnderflow()
    {
        var error = Assert.Throws<SqlMcpException>(() => SqlMetadataService.BuildQueryStoreRequest(
            "dbo", "SampleProcedure", null, "0001-01-01T00:00:00Z", null, null, Now));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
    }

    [Fact]
    public void Request_ComputesEarlyDateWindowInUtcBeforeSubtracting()
    {
        var request = SqlMetadataService.BuildQueryStoreRequest(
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
        var service = new SqlMetadataService(options, factory, new ReadonlySqlGuard(options));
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
        var contentService = new SqlMetadataService(contentOptions, new SqlConnectionFactory(contentOptions, new RejectCredentials()), new ReadonlySqlGuard(contentOptions));
        contentService.EnsureQueryResultBudget(mediumPayload);

        var structuredOptions = Options();
        structuredOptions.Limits.MaxResultMb = 1;
        structuredOptions.Response.Format = ResponseOptions.StructuredOnly;
        var structuredService = new SqlMetadataService(structuredOptions, new SqlConnectionFactory(structuredOptions, new RejectCredentials()), new ReadonlySqlGuard(structuredOptions));
        structuredService.EnsureQueryResultBudget(mediumPayload);

        var dualOptions = Options();
        dualOptions.Limits.MaxResultMb = 1;
        dualOptions.Response.Format = ResponseOptions.Dual;
        var dualService = new SqlMetadataService(dualOptions, new SqlConnectionFactory(dualOptions, new RejectCredentials()), new ReadonlySqlGuard(dualOptions));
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
        Assert.Throws<SqlMcpException>(() => SqlMetadataService.BuildQueryStoreRequest(
            "dbo", "SampleProcedure", since, null, null, null, Now));
    }

    [Theory]
    [InlineData("2026-10-11T03:00:00Z", "2026-10-11T02:00:00Z")]
    [InlineData("2026-10-11T02:00:00Z", "2026-10-11T02:00:00Z")]
    [InlineData("2026-08-01T00:00:00Z", "2026-10-11T02:00:00Z")]
    public void Request_RejectsReversedEmptyOrWideWindow(string since, string until)
    {
        Assert.Throws<SqlMcpException>(() => SqlMetadataService.BuildQueryStoreRequest(
            "dbo", "SampleProcedure", since, until, null, null, Now));
    }

    [Theory]
    [InlineData("total_duration")]
    [InlineData("avg_duration")]
    [InlineData("cpu")]
    [InlineData("logical_reads")]
    [InlineData("memory")]
    [InlineData("executions")]
    public void GeneratedQueries_ObeyStrictReadonlyPolicy(string sort)
    {
        var guard = new ReadonlySqlGuard(Options());
        guard.ValidateReadonlyQuery(SqlMetadataService.BuildQueryStoreSummarySql(sort));
        guard.ValidateReadonlyQuery(SqlMetadataService.QueryStorePlanSql);
    }

    [Fact]
    public void Sort_CannotInjectSql()
    {
        Assert.Throws<SqlMcpException>(() => SqlMetadataService.BuildQueryStoreSummarySql("cpu; DROP TABLE dbo.Sample"));
    }

    [Fact]
    public async Task InvalidRequests_NeverReadCredentials()
    {
        var options = Options();
        var factory = new SqlConnectionFactory(options, new RejectCredentials());
        var service = new SqlMetadataService(options, factory, new ReadonlySqlGuard(options));
        foreach (var planId in new[] { "0", "-1", "1; SELECT 1", "9223372036854775808", "1e2" })
        {
            var error = await Assert.ThrowsAsync<SqlMcpException>(() => service.GetQueryStorePlanAsync(
                "dbo", "SampleProcedure", planId, false, CancellationToken.None));
            Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
        }
        await Assert.ThrowsAsync<SqlMcpException>(() => service.GetQueryStoreSummaryAsync(
            "dbo", "SampleProcedure", null, null, 51, null, CancellationToken.None));
        await Assert.ThrowsAsync<SqlMcpException>(() => service.GetQueryStoreSummaryAsync(
            "dbo", "", null, null, null, null, CancellationToken.None));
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
        var result = JsonResponse.SuccessResult("probe", new { rows = new[] { new { id } } }, Options(), null, 1);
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
