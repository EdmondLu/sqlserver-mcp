using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using SqlServerMcp.Tools;

namespace SqlServerMcp.Tests;

public sealed class ToolRegistrationTests
{
    [Fact]
    public void AllRegisteredToolsRemainReadOnly()
    {
        var toolMethods = typeof(SqlServerMcpTools)
            .GetMethods()
            .Select(method => new
            {
                Method = method,
                Attribute = method.GetCustomAttributes(inherit: false)
                    .SingleOrDefault(attribute => attribute.GetType().Name == "McpServerToolAttribute")
            })
            .Where(item => item.Attribute is not null)
            .ToArray();

        // test_connection now has a single owner in the V4 catalog.
        Assert.DoesNotContain(toolMethods, t => t.Method.Name == "TestConnection");
        Assert.Equal(46, toolMethods.Length);
        Assert.Contains(toolMethods, tool => tool.Method.Name == nameof(SqlServerMcpTools.ReplaceReportPayloadFragment));
        foreach (var tool in toolMethods)
        {
            var readOnlyProperty = tool.Attribute!.GetType().GetProperty("ReadOnly");
            Assert.NotNull(readOnlyProperty);
            Assert.Equal(true, readOnlyProperty.GetValue(tool.Attribute));
        }
    }

    [Fact]
    public void ConfigureServerTools_DoesNotExposeDeploymentToolWhenDisabled()
    {
        var prodOptions = new SqlServerMcpOptions
        {
            Server = "prod-sql.example,1433",
            Database = "AppDb",
            AllowedDatabases = ["AppDb", "IntegrationDb", "AuditLogDb"],
            CredentialTarget = "sqlserver-mcp/prod"
        };

        using var provider = BuildProvider(prodOptions);
        var tools = provider.GetServices<McpServerTool>().ToArray();

        Assert.Equal(46, tools.Length);
        Assert.DoesNotContain(tools, t => t.ProtocolTool.Name == "deploy_tsql_script");
        Assert.All(tools, t => Assert.Equal(true, t.ProtocolTool.Annotations?.ReadOnlyHint));
    }

    [Fact]
    public void ConfigureServerTools_ExposesDeploymentToolOnlyWhenEnabledWithWritableDatabases()
    {
        var testOptions = new SqlServerMcpOptions
        {
            Server = "dev-sql.example,1433",
            Database = "AppDb_Dev",
            AllowedDatabases = ["AppDb_Dev", "AppDb_Archive", "AppDb_Test", "IntegrationDb_Dev"],
            CredentialTarget = "sqlserver-mcp/AppDb_Dev",
            Deployment = new DeploymentOptions
            {
                AllowModuleDeployment = true,
                AllowAdditiveTableDdl = true,
                WritableDatabases = ["AppDb_Dev", "AppDb_Test"]
            }
        };

        using var provider = BuildProvider(testOptions);
        var tools = provider.GetServices<McpServerTool>().ToArray();

        Assert.Equal(47, tools.Length);
        var deployTool = Assert.Single(tools, t => t.ProtocolTool.Name == "deploy_tsql_script");
        Assert.Equal(false, deployTool.ProtocolTool.Annotations?.ReadOnlyHint);
    }

    [Fact]
    public void ObjectTools_DefaultSchemaToDboWithoutRequiringSchemaInInputSchema()
    {
        var options = new SqlServerMcpOptions
        {
            Server = "dev-sql.example,1433",
            Database = "AppDb_Dev",
            CredentialTarget = "sqlserver-mcp/AppDb_Dev"
        };

        using var provider = BuildProvider(options);
        var tools = provider.GetServices<McpServerTool>().ToDictionary(t => t.ProtocolTool.Name);

        var targetToolNames = new[]
        {
            "get_module_definition",
            "describe_table",
            "get_object_overview",
            "get_indexes",
            "get_constraints",
            "get_foreign_keys",
            "profile_column",
            "compare_module_to_file",
            "compare_module_to_repo",
            "compare_table_to_file",
            "analyze_module_temp_tables",
            "get_dependencies",
            "get_callers",
            "get_callees",
            "get_dependency_graph"
        };

        foreach (var toolName in targetToolNames)
        {
            Assert.True(tools.TryGetValue(toolName, out var tool), $"Missing tool '{toolName}'.");
            var schema = tool.ProtocolTool.InputSchema;
            if (schema.TryGetProperty("required", out var required))
            {
                var reqNames = required.EnumerateArray().Select(e => e.GetString()).ToArray();
                Assert.DoesNotContain("service", reqNames);
                Assert.DoesNotContain("schema", reqNames);
                Assert.Contains("name", reqNames);
            }

            var props = schema.GetProperty("properties");
            Assert.False(props.TryGetProperty("service", out _));
            Assert.Equal("dbo", props.GetProperty("schema").GetProperty("default").GetString());
        }
    }

    [Fact]
    public void ExecutionTools_ExposeOptionalSqlSourcesAndOnlySupportedOptions()
    {
        using var provider = BuildProvider(new SqlServerMcpOptions
        {
            Server = "offline.invalid",
            Database = "SampleDb",
            CredentialTarget = "unused"
        });
        var tools = provider.GetServices<McpServerTool>().ToDictionary(t => t.ProtocolTool.Name);
        var instructions = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<McpServerOptions>>().Value.ServerInstructions;
        Assert.NotNull(instructions);
        Assert.InRange(instructions.Length, 1, 80);
        Assert.Contains("Prefer sqlFile", instructions);
        Assert.Contains("60 lines", instructions);
        Assert.Contains("repeated runs", instructions);

        string[] names = ["run_readonly_query", "run_readonly_batch", "describe_query_result", "explain_query_plan", "explain_query_plan_summary"];
        foreach (var name in names)
        {
            var tool = tools[name].ProtocolTool;
            Assert.Contains("Prefer sqlFile (write to a local .sql file and iterate via small edits) for SQL over ~60 lines / 3 KB or any SQL run more than once; use inline sql only for short one-off queries.", tool.Description);
            var schema = tool.InputSchema;
            var properties = schema.GetProperty("properties");
            Assert.True(properties.TryGetProperty("sql", out _));
            Assert.True(properties.TryGetProperty("sqlFile", out _));
            Assert.Contains(":PageIndex", properties.GetProperty("templateValues").GetProperty("description").GetString());
            Assert.Contains("SESSION_CONTEXT", properties.GetProperty("sessionContext").GetProperty("description").GetString());
            Assert.Equal(name != "describe_query_result", properties.TryGetProperty("timeoutSeconds", out _));
            var returnsRows = name is "run_readonly_query" or "run_readonly_batch";
            Assert.Equal(returnsRows, properties.TryGetProperty("rowFormat", out _));
            Assert.Equal(returnsRows, properties.TryGetProperty("includeColumnTypes", out _));
            if (schema.TryGetProperty("required", out var required))
            {
                Assert.Empty(required.EnumerateArray());
            }
        }
    }

    // These tests exercise individual method bindings without a running host.
    // V4IntegrationTests and V4ProcessTests cover the public catalog and its policies.
    internal static void RegisterTestMethods(IMcpServerBuilder builder, SqlServerMcpOptions options)
    {
        Type[] types = options.Deployment.IsEnabled
            ? [typeof(SqlServerMcpTools), typeof(SqlServerDeploymentTools)]
            : [typeof(SqlServerMcpTools)];
        builder.WithTools((IEnumerable<Type>)types);
    }

    private static ServiceProvider BuildProvider(SqlServerMcpOptions options)
    {
        var services = new ServiceCollection();
        services.AddSingleton(options);
        services.AddSingleton<IWindowsCredentialReader, StubCredentialReader>();
        services.AddSingleton<SqlConnectionFactory>();
        services.AddSingleton<ReadonlySqlGuard>();
        services.AddSingleton<DdlDeploymentSqlGuard>();
        services.AddSingleton<SqlMetadataService>();
        services.AddSingleton<SqlServerToolService>();
        services.AddSingleton<ILogger>(new LoggerConfiguration().CreateLogger());

        var builder = services.AddMcpServer(o => o.ServerInstructions = McpHost.ServerInstructions).ConfigureToolCallFilter();
        ToolRegistrationTests.RegisterTestMethods(builder, options);
        return services.BuildServiceProvider();
    }

    private sealed class StubCredentialReader : IWindowsCredentialReader
    {
        public WindowsCredential ReadGenericCredential(string target)
            => throw new InvalidOperationException("Unexpected credential access during tool registration.");
    }
}
