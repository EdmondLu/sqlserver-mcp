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
        SqlServerDeploymentTools.ConfigureServerTools(mcpBuilder, options);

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
