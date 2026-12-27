using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using SqlServerMcp.Tools;

namespace SqlServerMcp.Tests;

public sealed class McpToolCallFilterTests
{
    [Fact]
    public void ConfigureToolCallFilter_RegistersCallToolFilterInOptions()
    {
        var (provider, _) = BuildServerServices();
        using (provider)
        {
            var mcpOptions = provider.GetRequiredService<IOptions<McpServerOptions>>().Value;
            Assert.NotEmpty(mcpOptions.Filters.Request.CallToolFilters);
        }
    }

    [Fact]
    public async Task Filter_ReturnsExplicitMissingParameterErrorWithoutInvokingTool()
    {
        var (provider, tools) = BuildServerServices();
        using (provider)
        {
            var invoked = false;
            var handler = McpToolCallFilter.Apply((ctx, ct) =>
            {
                invoked = true;
                return tools["describe_table"].InvokeAsync(ctx, ct);
            });

            var result = await handler(
                CreateContext(provider, tools["describe_table"], "describe_table", """{}"""),
                CancellationToken.None);

            Assert.False(invoked);
            Assert.True(result.IsError);
            using var json = ParseContent(result);
            Assert.Equal(ErrorCodes.ConfigInvalid, json.RootElement.GetProperty("errorCode").GetString());
            Assert.Contains("name", json.RootElement.GetProperty("message").GetString(), StringComparison.Ordinal);
            var missing = json.RootElement.GetProperty("errorDetails").GetProperty("missingParameters");
            Assert.Equal("name", missing[0].GetString());
        }
    }

    [Fact]
    public async Task Filter_ReturnsExplicitUnknownParameterErrorWithCaseHint()
    {
        var (provider, tools) = BuildServerServices();
        using (provider)
        {
            var invoked = false;
            var handler = McpToolCallFilter.Apply((ctx, ct) =>
            {
                invoked = true;
                return tools["run_readonly_query"].InvokeAsync(ctx, ct);
            });

            var result = await handler(
                CreateContext(provider, tools["run_readonly_query"], "run_readonly_query", """{"Sql":"SELECT 1","max_rows":5}"""),
                CancellationToken.None);

            Assert.False(invoked);
            Assert.True(result.IsError);
            using var json = ParseContent(result);
            Assert.Equal(ErrorCodes.ConfigInvalid, json.RootElement.GetProperty("errorCode").GetString());
            var detail = json.RootElement.GetProperty("detail").GetString();
            Assert.Contains("did you mean 'sql'?", detail, StringComparison.Ordinal);
            Assert.Contains("'max_rows'", detail, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Filter_CatchesArgumentBindingFailureAndReturnsStructuredError()
    {
        var (provider, tools) = BuildServerServices();
        using (provider)
        {
            var handler = McpToolCallFilter.Apply((ctx, ct) => tools["run_readonly_query"].InvokeAsync(ctx, ct));

            var result = await handler(
                CreateContext(provider, tools["run_readonly_query"], "run_readonly_query", """{"sql":"SELECT 1","maxRows":"not-an-int"}"""),
                CancellationToken.None);

            Assert.True(result.IsError);
            using var json = ParseContent(result);
            Assert.Equal(ErrorCodes.ConfigInvalid, json.RootElement.GetProperty("errorCode").GetString());
            Assert.Equal("argument_binding", json.RootElement.GetProperty("errorDetails").GetProperty("stage").GetString());
            Assert.DoesNotContain("An error occurred invoking", json.RootElement.GetProperty("message").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Filter_AllowsDefaultSchemaOmissionAndCatchesUnhandledExceptions()
    {
        var (provider, tools) = BuildServerServices();
        using (provider)
        {
            var handler = McpToolCallFilter.Apply((ctx, ct) => tools["describe_table"].InvokeAsync(ctx, ct));

            var result = await handler(
                CreateContext(provider, tools["describe_table"], "describe_table", """{"name":"dbo.Orders"}"""),
                CancellationToken.None);

            // Reaches SqlServerToolService -> SqlConnectionFactory -> MissingCredentialReader without binding error.
            Assert.True(result.IsError);
            using var json = ParseContent(result);
            Assert.Equal(ErrorCodes.CredentialNotFound, json.RootElement.GetProperty("errorCode").GetString());

            var crashHandler = McpToolCallFilter.Apply((_, _) =>
                ValueTask.FromException<CallToolResult>(new InvalidOperationException("Boom Password=leak-secret")));
            var crashResult = await crashHandler(
                CreateContext(provider, tools["describe_table"], "describe_table", """{"name":"Orders"}"""),
                CancellationToken.None);

            Assert.True(crashResult.IsError);
            using var crashJson = ParseContent(crashResult);
            Assert.Equal(ErrorCodes.UnknownError, crashJson.RootElement.GetProperty("errorCode").GetString());
            var detail = crashJson.RootElement.GetProperty("detail").GetString();
            Assert.DoesNotContain("leak-secret", detail, StringComparison.Ordinal);
            Assert.Contains("<redacted>", detail, StringComparison.Ordinal);
        }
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
    [InlineData("find_column", "search", "column")]
    [InlineData("describe_table", "objectName", "name")]
    [InlineData("describe_table", "tableName", "name")]
    [InlineData("describe_table", "table", "name")]
    [InlineData("get_module_definition", "procName", "name")]
    [InlineData("get_module_definition", "moduleName", "name")]
    [InlineData("validate_tsql_file", "path", "filePath")]
    [InlineData("validate_tsql_file", "file", "filePath")]
    [InlineData("describe_table", "query", null)]
    [InlineData("find_objects", "statement", null)]
    public async Task Filter_RejectsSynonymsAndOnlyHintsDeclaredFields(string tool, string key, string? suggestion)
    {
        var (provider, tools) = BuildServerServices();
        using (provider)
        {
            var invoked = false;
            var handler = McpToolCallFilter.Apply((_, _) =>
            {
                invoked = true;
                return ValueTask.FromResult(new CallToolResult());
            });
            var arguments = JsonSerializer.Serialize(new Dictionary<string, string> { [key] = "value" });
            var result = await handler(CreateContext(provider, tools[tool], tool, arguments), CancellationToken.None);
            Assert.False(invoked);
            Assert.True(result.IsError);
            using var json = ParseContent(result);
            Assert.Equal(ErrorCodes.ConfigInvalid, json.RootElement.GetProperty("errorCode").GetString());
            var detail = json.RootElement.GetProperty("detail").GetString();
            if (suggestion is null)
            {
                Assert.DoesNotContain("did you mean", detail);
            }
            else
            {
                Assert.Contains($"'{key}' (did you mean '{suggestion}'?)", detail);
            }
        }
    }

    [Theory]
    [InlineData("find_objects", """{"modifiedSince":"2026-12-21","sortBy":"name","objectTypes":["trigger"]}""")]
    [InlineData("describe_table", """{"name":"Orders","mode":"summary","columnPattern":"*_id","includeTriggers":true}""")]
    [InlineData("get_module_definition", """{"name":"Sample","outline":true}""")]
    public async Task Filter_BindsNewInputsBeforeStubbedConnection(string tool, string arguments)
    {
        var (provider, tools) = BuildServerServices();
        using (provider)
        {
            var handler = McpToolCallFilter.Apply((ctx, ct) => tools[tool].InvokeAsync(ctx, ct));
            var result = await handler(CreateContext(provider, tools[tool], tool, arguments), CancellationToken.None);
            using var json = ParseContent(result);
            Assert.Equal(ErrorCodes.CredentialNotFound, json.RootElement.GetProperty("errorCode").GetString());
        }
    }

    [Theory]
    [InlineData("""{"name":"p","outline":true,"keyword":"x"}""")]
    [InlineData("""{"name":"p","outline":true,"keywords":[]}""")]
    [InlineData("""{"name":"p","outline":true,"startLine":1}""")]
    [InlineData("""{"name":"p","outline":true,"endLine":2}""")]
    public async Task Outline_RejectsSlicesBeforeOpeningConnection(string arguments)
    {
        var (provider, tools) = BuildServerServices();
        using (provider)
        {
            const string tool = "get_module_definition";
            var handler = McpToolCallFilter.Apply((ctx, ct) => tools[tool].InvokeAsync(ctx, ct));
            var result = await handler(CreateContext(provider, tools[tool], tool, arguments), CancellationToken.None);
            using var json = ParseContent(result);
            Assert.Equal(ErrorCodes.ConfigInvalid, json.RootElement.GetProperty("errorCode").GetString());
            Assert.Equal("outline=true cannot be combined with keyword/keywords/startLine/endLine.",
                json.RootElement.GetProperty("message").GetString());
        }
    }

    [Fact]
    public async Task Filter_BatchForwardsDiscoveryOptionsAndReportsNestedSynonyms()
    {
        var (provider, tools) = BuildServerServices();
        using (provider)
        {
            const string tool = "batch_metadata";
            var handler = McpToolCallFilter.Apply((ctx, ct) => tools[tool].InvokeAsync(ctx, ct));
            var result = await handler(CreateContext(provider, tools[tool], tool, """
                {"requests":[
                    {"operation":"describe_table","name":"t","mode":"compact","columnPattern":"sql","includeTriggers":true},
                    {"operation":"get_module_definition","name":"p","outline":true}
                ]}
                """), CancellationToken.None);
            Assert.False(result.IsError);
            using var json = ParseContent(result);
            var items = json.RootElement.GetProperty("items");
            Assert.Equal(ErrorCodes.CredentialNotFound, items[0].GetProperty("error").GetProperty("errorCode").GetString());
            Assert.Equal(ErrorCodes.CredentialNotFound, items[1].GetProperty("error").GetProperty("errorCode").GetString());

            var rejected = await handler(CreateContext(provider, tools[tool], tool,
                """{"requests":[{"operation":"describe_table","tableName":"t"}]}"""), CancellationToken.None);
            Assert.True(rejected.IsError);
            using var error = ParseContent(rejected);
            Assert.Contains("'requests[0].tableName' (did you mean 'name'?)", error.RootElement.GetProperty("detail").GetString());
        }
    }

    [Fact]
    public async Task Filter_BatchRejectsConflictingOptionsBeforeExecutingAnyItem()
    {
        var (provider, tools) = BuildServerServices();
        using (provider)
        {
            const string tool = "batch_metadata";
            var handler = McpToolCallFilter.Apply((ctx, ct) => tools[tool].InvokeAsync(ctx, ct));
            var result = await handler(CreateContext(provider, tools[tool], tool, """
                {"requests":[
                    {"operation":"describe_table","name":"t"},
                    {"operation":"get_module_definition","name":"p","outline":true,"keyword":"test"}
                ]}
                """), CancellationToken.None);
            Assert.True(result.IsError);
            using var response = ParseContent(result);
            var error = response.RootElement;
            Assert.Equal(ErrorCodes.ConfigInvalid, error.GetProperty("errorCode").GetString());
            Assert.Equal("preflight", error.GetProperty("errorDetails").GetProperty("stage").GetString());
            Assert.Equal(1, error.GetProperty("errorDetails").GetProperty("index").GetInt32());
            Assert.False(error.TryGetProperty("items", out _));
        }
    }

    private static (ServiceProvider Provider, Dictionary<string, McpServerTool> Tools) BuildServerServices()
    {
        var options = new SqlServerMcpOptions
        {
            Server = "localhost,1433",
            Database = "SampleDb",
            CredentialTarget = "missing-cred"
        };

        var services = new ServiceCollection();
        services.AddSingleton(options);
        services.AddSingleton<IWindowsCredentialReader, MissingCredentialReader>();
        services.AddSingleton<SqlConnectionFactory>();
        services.AddSingleton<ReadonlySqlGuard>();
        services.AddSingleton<DdlDeploymentSqlGuard>();
        services.AddSingleton<SqlMetadataService>();
        services.AddSingleton<SqlServerToolService>();
        services.AddSingleton<ILogger>(new LoggerConfiguration().CreateLogger());

        var mcpBuilder = services.AddMcpServer().ConfigureToolCallFilter();
        ToolRegistrationTests.RegisterTestMethods(mcpBuilder, options);

        var provider = services.BuildServiceProvider();
        var tools = provider.GetServices<McpServerTool>().ToDictionary(t => t.ProtocolTool.Name);
        return (provider, tools);
    }

    private static RequestContext<CallToolRequestParams> CreateContext(
        IServiceProvider services,
        McpServerTool matchedTool,
        string toolName,
        string argumentsJson)
    {
        var transport = new StreamServerTransport(Stream.Null, Stream.Null);
        var server = McpServer.Create(transport, new McpServerOptions(), loggerFactory: null, serviceProvider: services);
        using var doc = JsonDocument.Parse(argumentsJson);
        var args = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            args[prop.Name] = prop.Value.Clone();
        }

        var requestParams = new CallToolRequestParams
        {
            Name = toolName,
            Arguments = args
        };
        var rpc = new JsonRpcRequest { Method = RequestMethods.ToolsCall };
        return new RequestContext<CallToolRequestParams>(server, rpc, requestParams)
        {
            Services = services,
            MatchedPrimitive = matchedTool
        };
    }

    private static JsonDocument ParseContent(CallToolResult result)
    {
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        return JsonDocument.Parse(text.Text);
    }

    private sealed class MissingCredentialReader : IWindowsCredentialReader
    {
        public WindowsCredential ReadGenericCredential(string target)
            => throw new SqlMcpException(ErrorCodes.CredentialNotFound, $"Credential target '{target}' was not found.");
    }
}
