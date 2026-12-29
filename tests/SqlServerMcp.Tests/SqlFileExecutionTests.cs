using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using ModelContextProtocol.Protocol;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Features;
using SqlServerMcp.Features.Validation;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using SqlServerMcp.Mcp;

namespace SqlServerMcp.Tests;

public sealed class SqlFileExecutionTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sql");
    private readonly Serilog.Core.Logger _logger = new LoggerConfiguration().CreateLogger();
    private readonly SqlMetadataService _metadata;
    private readonly BoundTool _service;

    public SqlFileExecutionTests()
    {
        var options = new SqlServerMcpOptions
        {
            Server = "offline.invalid",
            Database = "SampleDb",
            CredentialTarget = "unused",
            Limits = new LimitOptions { CommandTimeoutSeconds = 15, MaxCommandTimeoutSeconds = 42 }
        };
        var backend = new SqlBackend(options, new OfflineReader(), ToolResponse.GetSuccessPayloadLengthBytes);
        _metadata = backend.Metadata;
        _service = new BoundTool(backend, _logger);
    }

    public void Dispose()
    {
        _logger.Dispose();
        File.Delete(_path);
    }

    [Theory]
    [InlineData(null, null, "Either 'sql' or 'sqlFile' is required.")]
    [InlineData("  ", "\t", "Either 'sql' or 'sqlFile' is required.")]
    [InlineData("SELECT 1", "missing.sql", "Specify either 'sql' or 'sqlFile', not both.")]
    [InlineData(null, "relative.sql", "filePath must be an absolute path.")]
    public async Task AllTools_ValidateSqlSourceBeforeExecution(string? sql, string? path, string message)
    {
        foreach (var call in Calls(sql, path))
        {
            var error = ReadError(await call, ErrorCodes.ConfigInvalid);
            Assert.Equal(message, error.GetProperty("message").GetString());
        }
    }

    [Fact]
    public async Task AllTools_GuardFileTextExactlyLikeInlineSql()
    {
        const string sql = "DELETE FROM dbo.Items; SELECT 1;";
        await File.WriteAllTextAsync(_path, sql, Encoding.Unicode);
        foreach (var (inline, file) in Calls(sql, null).Zip(Calls(" ", _path)))
        {
            var expected = ReadError(await inline, ErrorCodes.SqlGuardRejected);
            var actual = ReadError(await file, ErrorCodes.SqlGuardRejected);
            Assert.Equal(expected.GetProperty("detail").GetString(), actual.GetProperty("detail").GetString());
            Assert.Equal(expected.GetProperty("hint").GetString(), actual.GetProperty("hint").GetString());
            Assert.DoesNotContain(sql, actual.GetRawText());
        }
    }

    private IEnumerable<Task<CallToolResult>> Calls(string? sql, string? path,
        Dictionary<string, object?>? templateValues = null, Dictionary<string, object?>? sessionContext = null)
    {
        yield return _service.InvokeAsync("run_readonly_query", ctx => QueryTools.RunReadonlyQuery(ctx, sql, sqlFile: path, templateValues: templateValues, sessionContext: sessionContext));
        yield return _service.InvokeAsync("run_readonly_batch", ctx => QueryTools.RunReadonlyBatch(ctx, sql, sqlFile: path, templateValues: templateValues, sessionContext: sessionContext));
        yield return _service.InvokeAsync("describe_query_result", ctx => QueryTools.DescribeQueryResult(ctx, sql, sqlFile: path, templateValues: templateValues, sessionContext: sessionContext));
        yield return _service.InvokeAsync("explain_query_plan", ctx => QueryTools.ExplainQueryPlan(ctx, sql, includeXml: true, sqlFile: path, templateValues: templateValues, sessionContext: sessionContext));
        yield return _service.InvokeAsync("explain_query_plan", ctx => QueryTools.ExplainQueryPlan(ctx, sql, sqlFile: path, templateValues: templateValues, sessionContext: sessionContext));
    }

    [Theory]
    [InlineData(8, false, false)]
    [InlineData(4000, false, false)]
    [InlineData(4001, false, true)]
    [InlineData(37000, false, true)]
    [InlineData(37000, true, false)]
    public async Task Advice_UsesOriginalInlineLengthOnly(int length, bool file, bool expected)
    {
        var sql = "SELECT 1".PadRight(length);
        if (file)
        {
            await File.WriteAllTextAsync(_path, sql);
        }

        var input = new SqlMetadataService.SqlInput(file ? null : sql, file ? _path : " ");
        var (resolved, _) = await input.ResolveAsync(default);
        Assert.Equal(sql, resolved);
        var payload = JsonSerializer.SerializeToElement(input.WithAdvice(new { rowCount = 1 }), JsonResponse.Options);
        Assert.Equal(1, payload.GetProperty("rowCount").GetInt32());
        Assert.Equal(expected, payload.TryGetProperty("advice", out var advice));
        if (expected)
        {
            Assert.Equal($"Inline SQL was {length} chars. For iterative tuning or repeated runs, save it to a local .sql file, edit in place, and pass sqlFile.", advice.GetString());
        }
    }

    [Fact]
    public async Task AllTools_GuardExpandedSqlAndRejectInvalidContextBeforeConnecting()
    {
        const string sql = "SELECT :PageIndex WHERE {0};";
        await File.WriteAllTextAsync(_path, sql);
        var unsafeValues = new Dictionary<string, object?> { ["0"] = "1=1", [":PageIndex"] = "1; DELETE FROM dbo.Items" };
        foreach (var call in Calls(sql, null, unsafeValues).Concat(Calls(null, _path, unsafeValues)))
        {
            ReadError(await call, ErrorCodes.SqlGuardRejected);
        }

        var values = new Dictionary<string, object?> { ["0"] = "1=1", [":PageIndex"] = 1 };
        foreach (var call in Calls(null, _path, values, new() { ["invalid"] = new[] { 1 } }))
        {
            ReadError(await call, ErrorCodes.ConfigInvalid);
        }
    }

    [Fact]
    public async Task Page_ResumesWithOriginalTemplateAndContextWithoutAdvisingOnExpandedLength()
    {
        const string sql = "SELECT :Page;";
        var values = new Dictionary<string, object?> { [":Page"] = "1".PadRight(4500) };
        var context = new Dictionary<string, object?> { ["curr.company.pt_id"] = 123 };
        var input = new SqlMetadataService.SqlInput(sql, null);
        var (resolved, _) = await input.ResolveAsync(default, values);
        Assert.True(resolved.Length > 4000);
        var result = SqlMetadataService.BuildReadonlyQueryResult([], [], true, null, "next", true, 0, [],
            1, 100, 1, 0, "maxRows", null, input.InlineSql!, null, [], 1, templateValues: values, sessionContext: context);
        var payload = JsonSerializer.SerializeToElement(input.WithAdvice(result), JsonResponse.Options);
        Assert.False(payload.TryGetProperty("advice", out _));
        var next = payload.GetProperty("nextRequest");
        Assert.Equal(sql, next.GetProperty("sql").GetString());
        Assert.Equal(values[":Page"], next.GetProperty("templateValues").GetProperty(":Page").GetString());
        Assert.Equal(123, next.GetProperty("sessionContext").GetProperty("curr.company.pt_id").GetInt32());
    }

    [Fact]
    public async Task Cursor_RejectsChangedTemplateOrSessionContext()
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("run_readonly_query\nSELECT 1;\nnull"));
        var cursor = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new
        {
            offset = 1,
            fingerprint = $"SampleDb\n{Convert.ToHexString(hash).ToLowerInvariant()}"
        }));
        const string sql = "SELECT :Page;";
        var values = new Dictionary<string, object?> { [":Page"] = 1 };
        await Assert.ThrowsAsync<OfflineException>(() => _metadata.Queries.RunReadonlyQueryAsync(sql, cursor: cursor, templateValues: values));
        var context = new Dictionary<string, object?> { ["curr.company.pt_id"] = 1 };
        var ex = await Assert.ThrowsAsync<SqlMcpException>(() =>
            _metadata.Queries.RunReadonlyQueryAsync(sql, cursor: cursor, templateValues: values, sessionContext: context));
        Assert.Contains("stale", ex.Message);
        values[":Page"] = 2;
        ex = await Assert.ThrowsAsync<SqlMcpException>(() =>
            _metadata.Queries.RunReadonlyQueryAsync(sql, cursor: cursor, templateValues: values));
        Assert.Contains("stale", ex.Message);
    }

    [Fact]
    public async Task FileInput_AppliesTemplatesAndValidatesParameters()
    {
        await File.WriteAllTextAsync(_path, "SELECT 1 WHERE {0};");
        var result = await _service.InvokeAsync("describe_query_result", ctx =>
            QueryTools.DescribeQueryResult(ctx, sqlFile: _path,
                templateValues: new() { ["0"] = "1=1; DELETE FROM dbo.Items" }));
        ReadError(result, ErrorCodes.SqlGuardRejected);

        await File.WriteAllTextAsync(_path, "SELECT @id;");
        var invalid = new Dictionary<string, object?> { ["bad name"] = 1 };
        ReadError(await _service.InvokeAsync("run_readonly_query", ctx => QueryTools.RunReadonlyQuery(ctx, sqlFile: _path, parameters: invalid)), ErrorCodes.ConfigInvalid);
        ReadError(await _service.InvokeAsync("run_readonly_batch", ctx => QueryTools.RunReadonlyBatch(ctx, sqlFile: _path, parameters: invalid)), ErrorCodes.ConfigInvalid);
    }

    [Fact]
    public async Task FileInput_EnforcesFourMiBLimit()
    {
        await using (var stream = File.Create(_path))
        {
            stream.SetLength(SqlFileTextDecoder.MaxSqlFileBytes + 1);
        }

        var error = await Assert.ThrowsAsync<SqlMcpException>(() => _metadata.Queries.RunReadonlyQueryAsync(sqlFile: _path));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
        Assert.Contains("too large", error.Message);
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-8-bom")]
    [InlineData("utf-16le-bom")]
    [InlineData("utf-16be-bom")]
    [InlineData("gb18030")]
    public async Task FilePage_ReportsSourceAndResumesWithPathOnly(string encodingName)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var encoding = encodingName switch
        {
            "utf-8" => new UTF8Encoding(false),
            "utf-8-bom" => Encoding.UTF8,
            "utf-16le-bom" => Encoding.Unicode,
            "utf-16be-bom" => Encoding.BigEndianUnicode,
            _ => Encoding.GetEncoding(54936)
        };
        const string sql = "SELECT N'测试' AS label ORDER BY label;";
        await File.WriteAllTextAsync(_path, sql, encoding);
        var input = new SqlMetadataService.SqlInput(null, _path);
        var (text, source) = await input.ResolveAsync(default);
        Assert.Equal(sql, text);
        Assert.Equal(sql, input.Text);
        var result = SqlMetadataService.BuildReadonlyQueryResult([], [], true, null, "next", true, 0, [],
            1, 100, 1, 0, "maxRows", null, text, null, [], 1, source, "compact", true, 40);
        var json = JsonSerializer.SerializeToElement(result, JsonResponse.Options);
        Assert.DoesNotContain(sql, json.GetRawText());
        var file = json.GetProperty("sourceFile");
        Assert.Equal(3, file.EnumerateObject().Count());
        Assert.Equal(_path, file.GetProperty("path").GetString());
        Assert.Equal(encodingName, file.GetProperty("encoding").GetString());
        Assert.Equal(new FileInfo(_path).Length, file.GetProperty("byteLength").GetInt64());
        var next = json.GetProperty("nextRequest");
        Assert.False(next.TryGetProperty("templateValues", out _));
        Assert.False(next.TryGetProperty("sessionContext", out _));
        Assert.Equal(_path, next.GetProperty("sqlFile").GetString());
        Assert.Equal("next", next.GetProperty("cursor").GetString());
        Assert.Equal("compact", next.GetProperty("rowFormat").GetString());
        Assert.True(next.GetProperty("includeColumnTypes").GetBoolean());
        Assert.Equal(40, next.GetProperty("timeoutSeconds").GetInt32());
    }

    [Fact]
    public async Task Cursor_MatchesDecodedSqlAndRejectsChangedFile()
    {
        const string sql = "SELECT 1;";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"run_readonly_query\n{sql}\nnull"));
        var cursor = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new
        {
            offset = 1,
            fingerprint = $"SampleDb\n{Convert.ToHexString(hash).ToLowerInvariant()}"
        }));
        await File.WriteAllTextAsync(_path, sql, Encoding.Unicode);
        // A matching cursor passes validation and reaches the offline stub.
        await Assert.ThrowsAsync<OfflineException>(() => _metadata.Queries.RunReadonlyQueryAsync(sqlFile: _path, cursor: cursor));
        await File.WriteAllTextAsync(_path, "SELECT 2;");
        var error = await Assert.ThrowsAsync<SqlMcpException>(() => _metadata.Queries.RunReadonlyQueryAsync(sqlFile: _path, cursor: cursor));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
        Assert.Contains("stale", error.Message);
    }

    [Fact]
    public void FilePlan_RemovesStatementTextBeforeReturningXmlOrSummary()
    {
        const string plan = """<ShowPlanXML xmlns="urn:plan"><StmtSimple StatementText="SELECT 123" StatementType="SELECT" /></ShowPlanXML>""";
        var clean = SqlMetadataService.RemoveShowplanStatementText(plan);
        Assert.DoesNotContain("SELECT 123", clean);
        Assert.Contains("StatementType", clean);
        Assert.DoesNotContain("SELECT 123", JsonResponse.Success(SqlMetadataService.SummarizeShowplanXml([clean])));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(43)]
    public async Task Timeout_RejectsOutOfRangeRequestsOnAllFourTools(int seconds)
    {
        var results = new[]
        {
            await _service.InvokeAsync("run_readonly_query", ctx => QueryTools.RunReadonlyQuery(ctx, "SELECT 1", timeoutSeconds: seconds)),
            await _service.InvokeAsync("run_readonly_batch", ctx => QueryTools.RunReadonlyBatch(ctx, "SELECT 1", timeoutSeconds: seconds)),
            await _service.InvokeAsync("explain_query_plan", ctx => QueryTools.ExplainQueryPlan(ctx, "SELECT 1", includeXml: true, timeoutSeconds: seconds)),
            await _service.InvokeAsync("explain_query_plan", ctx => QueryTools.ExplainQueryPlan(ctx, "SELECT 1", timeoutSeconds: seconds))
        };
        foreach (var result in results)
        {
            var error = ReadError(result, ErrorCodes.ConfigInvalid);
            Assert.Equal("timeoutSeconds must be between 1 and 42.", error.GetProperty("message").GetString());
        }
    }

    [Theory]
    [InlineData(null, 15)]
    [InlineData(1, 1)]
    [InlineData(42, 42)]
    public void Timeout_SetsCommandWithoutChangingDefault(int? seconds, int expected)
    {
        using var connection = new SqlConnection();
        using var command = _metadata.CreateCommand(connection, "SELECT 1", _metadata.ResolveCommandTimeoutSeconds(seconds));
        Assert.Equal(expected, command.CommandTimeout);
        using var other = _metadata.CreateCommand(connection, "SELECT 1");
        Assert.Equal(15, other.CommandTimeout);
    }

    [Fact]
    public async Task Timeout_ReturnsActionableGuidance()
    {
        await File.WriteAllTextAsync(_path, "SELECT 1");
        var result = await _service.InvokeAsync("run_readonly_query", ctx => QueryTools.RunReadonlyQuery(ctx, sqlFile: _path, cancellationToken: new CancellationToken(true)));
        var error = ReadError(result, ErrorCodes.SqlTimeout);
        Assert.Contains("timeoutSeconds", error.GetProperty("hint").GetString());
        Assert.Contains("42", error.GetProperty("suggestions").GetRawText());
        Assert.Contains("get_query_store_summary", error.GetProperty("suggestions").GetRawText());
    }

    [Fact]
    public void ReadOnlyAliasesUseCanonicalFormatsWithoutChangingDefaults()
    {
        Assert.Equal("objects", SqlMetadataService.NormalizeRowFormat(null));
        Assert.Equal("compact", SqlMetadataService.NormalizeRowFormat("array"));
        Assert.Equal("summary", TsqlValidation.NormalizeValidationDetailLevel(null));
        Assert.Equal("full", TsqlValidation.NormalizeValidationDetailLevel("detailed"));
        Assert.Throws<SqlMcpException>(() => TsqlValidation.NormalizeValidationDetailLevel("invalid"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("arrays")]
    public async Task RowFormat_RejectsUnknownFormats(string format)
    {
        var query = await _service.InvokeAsync("run_readonly_query", ctx => QueryTools.RunReadonlyQuery(ctx, "SELECT 1", rowFormat: format));
        var batch = await _service.InvokeAsync("run_readonly_batch", ctx => QueryTools.RunReadonlyBatch(ctx, "SELECT 1", rowFormat: format));
        foreach (var result in new[] { query, batch })
        {
            var error = ReadError(result, ErrorCodes.ConfigInvalid);
            Assert.Contains("objects, compact", error.GetProperty("message").GetString());
        }
    }

    private static JsonElement ReadError(CallToolResult result, string expectedCode)
    {
        Assert.True(result.IsError);
        var content = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        var error = JsonSerializer.Deserialize<JsonElement>(content.Text);
        Assert.Equal(expectedCode, error.GetProperty("errorCode").GetString());
        return error;
    }

    private sealed class OfflineException : Exception;

    private sealed class OfflineReader : IWindowsCredentialReader
    {
        public WindowsCredential ReadGenericCredential(string target) => throw new OfflineException();
    }
}
