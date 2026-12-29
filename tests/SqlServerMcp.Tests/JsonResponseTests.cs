using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;

namespace SqlServerMcp.Tests;

public sealed class JsonResponseTests
{
    [Fact]
    public void Success_PreservesDecimalText()
    {
        var json = JsonResponse.Success(new { amount = 123.4500m });

        Assert.Contains("123.4500", json);
    }

    [Fact]
    public void Error_UsesStructuredShape()
    {
        var json = JsonResponse.Error(ErrorCodes.SqlGuardRejected, "Rejected.", "detail", "hint");

        Assert.Contains("\"ok\": false", json);
        Assert.Contains(ErrorCodes.SqlGuardRejected, json);
        Assert.Contains("detail", json);
        Assert.Contains("hint", json);
    }

    [Fact]
    public void Error_RedactsCommonSecretsFromMessageAndDetail()
    {
        var json = JsonResponse.Error(
            ErrorCodes.UnknownError,
            "Login failed; Password=super-secret; Authorization: Bearer token-value",
            "url=https://example.invalid/?api_key=query-secret and {\"password\":\"json-secret\"}");

        Assert.DoesNotContain("super-secret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("token-value", json, StringComparison.Ordinal);
        Assert.DoesNotContain("query-secret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("json-secret", json, StringComparison.Ordinal);
        Assert.Contains("<redacted>", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ResponseOptions.ContentJson)]
    [InlineData(ResponseOptions.StructuredOnly)]
    [InlineData(ResponseOptions.Dual)]
    public void EarlyMeasurementMatchesSdkBytesIncludingEscapingAndNestedErrors(string format)
    {
        // An offline response has no timestamp, so measuring it twice has no timing variance.
        var options = new SqlServerMcpOptions
        {
            IsOffline = true, Server = "offline", Database = "offline", CredentialTarget = "",
            Response = new() { Format = format }
        };
        var body = new
        {
            text = "中文 😀 \n \"quoted\" <x/>", id = long.MaxValue,
            items = new[] { new { error = new { message = "Password=hidden-value" } } }
        };
        var result = ToolResponse.SuccessResult("probe", body, options, null, 0);
        var expected = JsonSerializer.SerializeToUtf8Bytes(result, McpJsonUtilities.DefaultOptions);
        Assert.Equal(expected.LongLength, ToolResponse.GetSuccessPayloadLengthBytes(body, options));
        Assert.DoesNotContain("hidden-value", System.Text.Encoding.UTF8.GetString(expected));
    }

    [Fact]
    public void SuccessResult_ReturnsCompleteJsonOnlyInTextBlock()
    {
        var result = ToolResponse.SuccessResult(
            "probe",
            new { columns = new[] { "id" }, rows = new[] { new { id = 1 } } },
            new SqlServerMcpOptions
            {
                Server = "server,1433",
                Database = "SampleDb",
                CredentialTarget = "credential",
                Connection = new ConnectionOptions { ApplicationIntent = "ReadOnly" }
            },
            "reader",
            12);

        using var json = ParseContent(result);
        Assert.Equal("id", json.RootElement.GetProperty("columns")[0].GetString());
        Assert.Equal(1, json.RootElement.GetProperty("rows")[0].GetProperty("id").GetInt32());
        Assert.Equal("SampleDb", json.RootElement
            .GetProperty("connectionContext")
            .GetProperty("database")
            .GetString());
        Assert.False(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        Assert.DoesNotContain("\n", text.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void SuccessResult_AllowsStructuredSummaryObject()
    {
        var result = ToolResponse.SuccessResult(
            "plan",
            new { summary = new { risks = Array.Empty<object>() } },
            new SqlServerMcpOptions
            {
                Server = "server",
                Database = "db",
                CredentialTarget = "credential"
            },
            null,
            1);

        using var json = ParseContent(result);
        Assert.Equal(0, json.RootElement.GetProperty("summary").GetProperty("risks").GetArrayLength());
        Assert.False(result.IsError);
    }

    [Fact]
    public void ErrorResult_IncludesStructuredGuardDetails()
    {
        var result = ToolResponse.ErrorResult(
            "run_readonly_batch",
            ErrorCodes.SqlGuardRejected,
            "Rejected.",
            new SqlServerMcpOptions
            {
                Server = "server",
                Database = "db",
                CredentialTarget = "credential"
            },
            null,
            1,
            errorDetails: new { stage = "ast_validation", reasons = new[] { "permanent write" } });

        using var json = ParseContent(result);
        Assert.True(result.IsError);
        Assert.False(json.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(ErrorCodes.SqlGuardRejected, json.RootElement.GetProperty("errorCode").GetString());
        var details = json.RootElement.GetProperty("errorDetails");
        Assert.Equal("ast_validation", details.GetProperty("stage").GetString());
        Assert.Equal("permanent write", details.GetProperty("reasons")[0].GetString());
    }

    [Fact]
    public void SuccessResult_RedactsNestedPerItemErrorsButPreservesOrdinaryData()
    {
        var result = ToolResponse.SuccessResult(
            "batch",
            new
            {
                items = new[]
                {
                    new
                    {
                        error = "Password=nested-secret",
                        data = "Password=ordinary-result-data"
                    }
                }
            },
            new SqlServerMcpOptions
            {
                Server = "server",
                Database = "db",
                CredentialTarget = "credential"
            },
            null,
            1);

        using var json = ParseContent(result);
        var item = json.RootElement.GetProperty("items")[0];
        Assert.DoesNotContain("nested-secret", item.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Contains("ordinary-result-data", item.GetProperty("data").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void SuccessResult_PreservesRowsAndPaginationWhenSummaryExists()
    {
        var result = ToolResponse.SuccessResult("probe", new
        {
            summary = "A summary must not replace data.",
            rows = new[] { new { text = "中文\n\"quoted\"", missing = (string?)null, amount = 123.4500m } },
            hasMore = true,
            nextCursor = "opaque-cursor",
            resultInfo = new { truncated = true }
        }, new SqlServerMcpOptions { Server = "server", Database = "db", CredentialTarget = "credential" }, null, 1);

        using var json = ParseContent(result);
        var row = json.RootElement.GetProperty("rows")[0];
        Assert.Equal("中文\n\"quoted\"", row.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("missing").ValueKind);
        Assert.Equal(123.4500m, row.GetProperty("amount").GetDecimal());
        Assert.True(json.RootElement.GetProperty("hasMore").GetBoolean());
        Assert.Equal("opaque-cursor", json.RootElement.GetProperty("nextCursor").GetString());
        Assert.True(json.RootElement.GetProperty("resultInfo").GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void ErrorResult_RedactsSecretsInFullTextPayload()
    {
        var result = ToolResponse.ErrorResult("probe", ErrorCodes.UnknownError,
            "Password=message-secret", new SqlServerMcpOptions
            { Server = "server", Database = "db", CredentialTarget = "credential" }, null, 1,
            detail: "Password=detail-secret", hint: "Password=hint-secret",
            errorDetails: new { nested = "Password=nested-secret" });

        using var json = ParseContent(result);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        foreach (var secret in new[] { "message-secret", "detail-secret", "hint-secret", "nested-secret" })
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        Assert.Contains("<redacted>", text, StringComparison.Ordinal);
        Assert.True(result.IsError);
    }

    [Fact]
    public void SuccessResult_SupportsStructuredOnlyAndDualResponseModes()
    {
        var structuredOptions = new SqlServerMcpOptions
        {
            Server = "server",
            Database = "db",
            CredentialTarget = "credential",
            Response = new ResponseOptions { Format = ResponseOptions.StructuredOnly }
        };
        var structured = ToolResponse.SuccessResult("probe", new { count = 2 }, structuredOptions, "reader", 5);
        Assert.Empty(structured.Content);
        Assert.NotNull(structured.StructuredContent);
        Assert.Equal(2, structured.StructuredContent.Value.GetProperty("count").GetInt32());
        Assert.False(structured.IsError);

        var dualOptions = new SqlServerMcpOptions
        {
            Server = "server",
            Database = "db",
            CredentialTarget = "credential",
            Response = new ResponseOptions { Format = ResponseOptions.Dual }
        };
        var dual = ToolResponse.SuccessResult("probe", new { count = 3 }, dualOptions, "reader", 5);
        Assert.NotNull(dual.StructuredContent);
        Assert.Equal(3, dual.StructuredContent.Value.GetProperty("count").GetInt32());
        var text = Assert.IsType<TextContentBlock>(Assert.Single(dual.Content));
        using var json = JsonDocument.Parse(text.Text);
        Assert.Equal(3, json.RootElement.GetProperty("count").GetInt32());

        var dualError = ToolResponse.ErrorResult("probe", ErrorCodes.ConfigInvalid, "bad arg", dualOptions, null, 1);
        Assert.True(dualError.IsError);
        Assert.NotNull(dualError.StructuredContent);
        Assert.Equal(ErrorCodes.ConfigInvalid, dualError.StructuredContent.Value.GetProperty("errorCode").GetString());
        var errText = Assert.IsType<TextContentBlock>(Assert.Single(dualError.Content));
        using var errJson = JsonDocument.Parse(errText.Text);
        Assert.Equal(ErrorCodes.ConfigInvalid, errJson.RootElement.GetProperty("errorCode").GetString());
    }

    private static JsonDocument ParseContent(CallToolResult result)
    {
        Assert.Null(result.StructuredContent);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        return JsonDocument.Parse(text.Text);
    }
}
