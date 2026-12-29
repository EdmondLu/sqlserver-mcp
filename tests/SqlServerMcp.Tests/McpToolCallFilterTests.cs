using System.Text.Json;
using ModelContextProtocol.Protocol;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Tests;

[Collection(nameof(V4ToolTestHost))]
public sealed class McpToolCallFilterTests
{
    [Fact]
    public void ConfigureToolCallFilter_RegistersCallToolFilterInOptions()
    {
        using var host = new V4ToolTestHost();
        Assert.Single(host.Options.Filters.Request.CallToolFilters);
        Assert.True(host.Options.ScopeRequests);
    }

    [Fact]
    public async Task Filter_ReturnsExplicitMissingParameterErrorWithoutInvokingTool()
    {
        using var host = new V4ToolTestHost();
        var invoked = false;
        var error = await host.CallAsync("describe_table", "{}", error: true, terminal: (ctx, ct) =>
        {
            invoked = true;
            return host.Tools["describe_table"].InvokeAsync(ctx, ct);
        });

        Assert.False(invoked);
        Assert.Equal(ErrorCodes.ConfigInvalid, error.GetProperty("errorCode").GetString());
        Assert.Contains("name", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        var missing = error.GetProperty("errorDetails").GetProperty("missingParameters");
        Assert.Equal("name", Assert.Single(missing.EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Filter_ReturnsExplicitUnknownParameterErrorWithCaseHint()
    {
        using var host = new V4ToolTestHost();
        var invoked = false;
        var error = await host.CallAsync("run_readonly_query", """{"Sql":"SELECT 1","max_rows":5}""",
            error: true, terminal: (ctx, ct) =>
            {
                invoked = true;
                return host.Tools["run_readonly_query"].InvokeAsync(ctx, ct);
            });

        Assert.False(invoked);
        Assert.Equal(ErrorCodes.ConfigInvalid, error.GetProperty("errorCode").GetString());
        var detail = error.GetProperty("detail").GetString();
        Assert.Contains("did you mean 'sql'?", detail, StringComparison.Ordinal);
        Assert.Contains("'max_rows'", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Filter_CatchesArgumentBindingFailureAndReturnsStructuredError()
    {
        using var host = new V4ToolTestHost();
        var error = await host.CallAsync("run_readonly_query",
            """{"sql":"SELECT 1","maxRows":"not-an-int"}""", error: true);

        Assert.Equal(ErrorCodes.ConfigInvalid, error.GetProperty("errorCode").GetString());
        Assert.Equal("argument_binding", error.GetProperty("errorDetails").GetProperty("stage").GetString());
        Assert.DoesNotContain("An error occurred invoking", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, host.CredentialReads);
    }

    [Fact]
    public async Task Filter_AllowsDefaultSchemaOmissionAndCatchesUnhandledExceptions()
    {
        using var host = new V4ToolTestHost();
        var error = await host.CallAsync("describe_table", """{"name":"dbo.Orders"}""", error: true);
        Assert.Equal(ErrorCodes.CredentialNotFound, error.GetProperty("errorCode").GetString());
        Assert.Equal(1, host.CredentialReads);

        var crash = await host.CallAsync("describe_table", """{"name":"Orders"}""", error: true,
            terminal: (_, _) => ValueTask.FromException<CallToolResult>(
                new InvalidOperationException("Boom Password=leak-secret")));
        Assert.Equal(ErrorCodes.UnknownError, crash.GetProperty("errorCode").GetString());
        var detail = crash.GetProperty("detail").GetString();
        Assert.DoesNotContain("leak-secret", detail, StringComparison.Ordinal);
        Assert.Contains("<redacted>", detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("run_readonly_query", "query", "sql")]
    [InlineData("run_readonly_query", "sqlText", "sql")]
    [InlineData("run_readonly_query", "statement", "sql")]
    [InlineData("run_readonly_query", "COMMAND", "sql")]
    [InlineData("find_objects", "query", "keyword")]
    [InlineData("find_objects", "pattern", "keyword")]
    [InlineData("find_objects", "term", "keyword")]
    [InlineData("find_objects", "text", "keyword")]
    [InlineData("find_objects", "search", "keyword")]
    [InlineData("profile_column", "search", "column")]
    [InlineData("describe_table", "objectName", "name")]
    [InlineData("describe_table", "tableName", "name")]
    [InlineData("describe_table", "table", "name")]
    [InlineData("get_module_definition", "procName", "name")]
    [InlineData("get_module_definition", "moduleName", "name")]
    [InlineData("validate_tsql", "path", "filePath")]
    [InlineData("validate_tsql", "file", "filePath")]
    [InlineData("describe_table", "query", null)]
    [InlineData("find_objects", "statement", null)]
    public async Task Filter_RejectsSynonymsAndOnlyHintsDeclaredFields(string tool, string key, string? suggestion)
    {
        using var host = new V4ToolTestHost();
        var invoked = false;
        var arguments = JsonSerializer.Serialize(new Dictionary<string, string> { [key] = "value" });
        var error = await host.CallAsync(tool, arguments, error: true, terminal: (_, _) =>
        {
            invoked = true;
            return ValueTask.FromResult(new CallToolResult());
        });
        Assert.False(invoked);
        Assert.Equal(ErrorCodes.ConfigInvalid, error.GetProperty("errorCode").GetString());
        var detail = error.GetProperty("detail").GetString();
        if (suggestion is null)
        {
            Assert.DoesNotContain("did you mean", detail);
        }
        else
        {
            Assert.Contains($"'{key}' (did you mean '{suggestion}'?)", detail);
        }
    }

    [Theory]
    [InlineData("find_objects", """{"modifiedSince":"2026-12-21","sortBy":"name","objectTypes":["trigger"]}""")]
    [InlineData("find_objects", """{"column":"OrderId"}""")]
    [InlineData("describe_table", """{"name":"Orders","mode":"summary","columnPattern":"*_id","includeTriggers":true}""")]
    [InlineData("describe_table", """{"name":"Orders","includeIndexes":true,"includeConstraints":true,"includeForeignKeys":true}""")]
    [InlineData("get_module_definition", """{"name":"Sample","outline":true}""")]
    [InlineData("get_module_definition", """{"name":"Sample","analyzeTempTables":true}""")]
    [InlineData("get_dependencies", """{"name":"Sample","direction":"callers"}""")]
    [InlineData("get_dependencies", """{"name":"Sample","direction":"callees"}""")]
    [InlineData("get_dependencies", """{"name":"Sample","maxDepth":2}""")]
    [InlineData("explain_query_plan", """{"sql":"SELECT :PageIndex","templateValues":{":PageIndex":1},"sessionContext":{"id":1}}""")]
    [InlineData("explain_query_plan", """{"sql":"SELECT :PageIndex","templateValues":{":PageIndex":1},"sessionContext":{"id":1},"includeXml":true}""")]
    public async Task Filter_BindsNewInputsBeforeStubbedConnection(string tool, string arguments)
    {
        using var host = new V4ToolTestHost();
        var error = await host.CallAsync(tool, arguments, error: true);
        Assert.Equal(ErrorCodes.CredentialNotFound, error.GetProperty("errorCode").GetString());
        Assert.Equal(1, host.CredentialReads);
    }

    [Theory]
    [InlineData("""{"name":"p","outline":true,"keyword":"x"}""")]
    [InlineData("""{"name":"p","outline":true,"keywords":[]}""")]
    [InlineData("""{"name":"p","outline":true,"startLine":1}""")]
    [InlineData("""{"name":"p","outline":true,"endLine":2}""")]
    public async Task Outline_RejectsSlicesBeforeOpeningConnection(string arguments)
    {
        using var host = new V4ToolTestHost();
        var error = await host.CallAsync("get_module_definition", arguments, error: true);
        Assert.Equal(ErrorCodes.ConfigInvalid, error.GetProperty("errorCode").GetString());
        Assert.Equal("outline=true cannot be combined with keyword/keywords/startLine/endLine.",
            error.GetProperty("message").GetString());
        Assert.Equal(0, host.CredentialReads);
    }

    [Fact]
    public async Task Filter_BatchForwardsDiscoveryOptionsAndReportsNestedSynonyms()
    {
        using var host = new V4ToolTestHost();
        var response = await host.CallAsync("batch_metadata", """
            {"requests":[
                {"operation":"describe_table","name":"t","mode":"compact","columnPattern":"sql","includeTriggers":true},
                {"operation":"get_module_definition","name":"p","outline":true}
            ]}
            """);
        var items = response.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal(ErrorCodes.CredentialNotFound, items[0].GetProperty("error").GetProperty("errorCode").GetString());
        Assert.Equal(ErrorCodes.CredentialNotFound, items[1].GetProperty("error").GetProperty("errorCode").GetString());

        var error = await host.CallAsync("batch_metadata",
            """{"requests":[{"operation":"describe_table","tableName":"t"}]}""", error: true);
        Assert.Equal(ErrorCodes.ConfigInvalid, error.GetProperty("errorCode").GetString());
        Assert.Contains("'requests[0].tableName' (did you mean 'name'?)", error.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Filter_BatchRejectsConflictingOptionsBeforeExecutingAnyItem()
    {
        using var host = new V4ToolTestHost();
        var error = await host.CallAsync("batch_metadata", """
            {"requests":[
                {"operation":"describe_table","name":"t"},
                {"operation":"get_module_definition","name":"p","outline":true,"keyword":"test"}
            ]}
            """, error: true);
        Assert.Equal(ErrorCodes.ConfigInvalid, error.GetProperty("errorCode").GetString());
        Assert.Equal("preflight", error.GetProperty("errorDetails").GetProperty("stage").GetString());
        Assert.Equal(1, error.GetProperty("errorDetails").GetProperty("index").GetInt32());
        Assert.False(error.TryGetProperty("items", out _));
        Assert.Equal(0, host.CredentialReads);
    }
}
