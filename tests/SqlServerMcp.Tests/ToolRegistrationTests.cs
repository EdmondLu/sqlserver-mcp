using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Tests;

[Collection(nameof(V4ToolTestHost))]
public sealed class ToolRegistrationTests
{
    [Fact]
    public void Catalog_ExposesOnlyPublicToolsAndMarksEveryReadOnlyOperation()
    {
        using var host = new V4ToolTestHost();
        Assert.Equal(35, host.Tools.Count);
        Assert.Equal(StdioBaseline.Tools.Select(t => t.Name).Order(), host.Tools.Keys.Order());
        foreach (var (name, tool) in host.Tools)
        {
            var annotations = tool.ProtocolTool.Annotations;
            Assert.NotNull(annotations);
            var writesDatabase = name is "deploy_tsql_script" or "execute_dml" or "execute_procedure";
            Assert.Equal(!writesDatabase && name != "reload_connection", annotations.ReadOnlyHint);
            if (writesDatabase || name == "reload_connection")
                Assert.Equal(writesDatabase, annotations.DestructiveHint);
        }
        Assert.Equal(0, host.CredentialReads);
    }

    [Theory]
    [InlineData(false, "MainDb", ErrorCodes.DeploymentNotAllowed)]
    [InlineData(true, "ArchiveDb", ErrorCodes.DeploymentNotAllowed)]
    [InlineData(true, "MainDb", ErrorCodes.CredentialNotFound)]
    public async Task DeploymentTool_IsVisibleButOnlyAuthorizedTargetsReachPreview(
        bool allowDeployment, string database, string expected)
    {
        using var host = new V4ToolTestHost(allowDeployment);
        Assert.Equal(35, host.Tools.Count);
        var deploy = host.Tools["deploy_tsql_script"].ProtocolTool;
        Assert.False(deploy.Annotations!.ReadOnlyHint);
        Assert.True(deploy.InputSchema.GetProperty("properties").GetProperty("dryRun").GetProperty("default").GetBoolean());

        var response = await host.CallAsync("deploy_tsql_script",
            $$"""{"database":"{{database}}","script":"CREATE PROCEDURE dbo.P_Sample AS SELECT 1;"}""", error: true);
        Assert.Equal(expected, response.GetProperty("errorCode").GetString());
        Assert.Equal(expected == ErrorCodes.CredentialNotFound ? 1 : 0, host.CredentialReads);
    }

    [Fact]
    public void ObjectTools_DefaultSchemaToDboWithoutRequiringSchemaInInputSchema()
    {
        using var host = new V4ToolTestHost();
        string[] names = ["get_module_definition", "describe_table", "get_object_overview", "profile_column",
            "get_dependencies", "compare_local_to_db", "compare_modules"];
        foreach (var name in names)
        {
            var schema = host.Tools[name].ProtocolTool.InputSchema;
            var required = schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.DoesNotContain("service", required);
            Assert.DoesNotContain("schema", required);
            Assert.Contains("name", required);
            Assert.Contains("connection", required);
            Assert.Contains("database", required);
            var props = schema.GetProperty("properties");
            Assert.False(props.TryGetProperty("service", out _));
            Assert.Equal("dbo", props.GetProperty("schema").GetProperty("default").GetString());
        }

        var table = host.Tools["describe_table"].ProtocolTool.InputSchema.GetProperty("properties");
        foreach (var option in new[] { "includeIndexes", "includeConstraints", "includeForeignKeys" })
            Assert.True(table.TryGetProperty(option, out _));
        var module = host.Tools["get_module_definition"].ProtocolTool.InputSchema.GetProperty("properties");
        Assert.False(module.GetProperty("analyzeTempTables").GetProperty("default").GetBoolean());
        var dependencies = host.Tools["get_dependencies"].ProtocolTool.InputSchema.GetProperty("properties");
        Assert.Equal("both", dependencies.GetProperty("direction").GetProperty("default").GetString());
        Assert.True(dependencies.TryGetProperty("maxDepth", out _));
    }

    [Fact]
    public void ExecutionTools_ExposeOptionalSqlSourcesAndOnlySupportedOptions()
    {
        using var host = new V4ToolTestHost();
        var instructions = host.Options.ServerInstructions;
        Assert.NotNull(instructions);
        Assert.Contains("connection and database", instructions);
        Assert.EndsWith(McpHost.ServerInstructions, instructions);
        Assert.InRange(McpHost.ServerInstructions.Length, 1, 80);
        Assert.Contains("Prefer sqlFile", instructions);
        Assert.Contains("60 lines", instructions);
        Assert.Contains("repeated runs", instructions);

        string[] names = ["run_readonly_query", "run_readonly_batch", "describe_query_result", "explain_query_plan"];
        foreach (var name in names)
        {
            var tool = host.Tools[name].ProtocolTool;
            var schema = tool.InputSchema;
            var properties = schema.GetProperty("properties");
            Assert.True(properties.TryGetProperty("sql", out _));
            Assert.True(properties.TryGetProperty("sqlFile", out _));
            Assert.True(properties.TryGetProperty("templateValues", out var templates));
            Assert.True(properties.TryGetProperty("sessionContext", out var session));
            if (name == "explain_query_plan")
            {
                // V4 combines summary and XML in one tool with a shorter description.
                Assert.Contains("compact summary", tool.Description);
                Assert.Contains("includeXml", tool.Description);
                Assert.False(properties.GetProperty("includeXml").GetProperty("default").GetBoolean());
            }
            else
            {
                Assert.Contains("Prefer sqlFile (write to a local .sql file and iterate via small edits) for SQL over ~60 lines / 3 KB or any SQL run more than once; use inline sql only for short one-off queries.", tool.Description);
                Assert.Contains(":PageIndex", templates.GetProperty("description").GetString());
                Assert.Contains("SESSION_CONTEXT", session.GetProperty("description").GetString());
            }
            Assert.Equal(name != "describe_query_result", properties.TryGetProperty("timeoutSeconds", out _));
            var returnsRows = name is "run_readonly_query" or "run_readonly_batch";
            Assert.Equal(returnsRows, properties.TryGetProperty("rowFormat", out _));
            Assert.Equal(returnsRows, properties.TryGetProperty("includeColumnTypes", out _));
            Assert.Equal(["connection", "database"], schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        }
    }
}
