using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Core.Validation;
using SqlServerMcp.Features.Batch;
using SqlServerMcp.Features.Catalog;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Runtime;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class ToolContractFixTests : IDisposable
{
    private sealed class OfflineReader : IWindowsCredentialReader
    {
        public int Reads;
        public WindowsCredential ReadGenericCredential(string target)
        {
            Interlocked.Increment(ref Reads);
            throw new SqlMcpException(ErrorCodes.CredentialNotFound, "Offline test.");
        }
    }

    private sealed class Events : ILogEventSink
    {
        public readonly List<LogEvent> Items = [];
        public void Emit(LogEvent logEvent) => Items.Add(logEvent);
    }

    private readonly Events _events = new();
    private readonly Logger _logger;
    private readonly OfflineReader _reader = new();
    private readonly TargetRuntime _backend;
    private readonly BoundTool _service;

    public ToolContractFixTests()
    {
        _logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(_events).CreateLogger();
        var config = SqlServerRouterTests.Parse("""
            {
              "configVersion": 1, "toolGroups": ["core", "lowcode"],
              "logging": { "logSql": true }, "limits": { "maxResultMb": 1 },
              "profiles": { "sample": { "permissions": ["SELECT", "EXECUTE", "INSERT"], "allowedProcedures": ["demo.Seed"] } },
              "connections": {
                "lab": { "server": "lab.invalid", "credentialId": "unused",
                    "databases": { "SampleDb": { "profile": "sample", "extensions": ["dep"] } } }
              }
            }
            """);
        var registry = new ConnectionRegistry(config, "test.json", _reader, ToolResponse.GetSuccessPayloadLengthBytes);
        _backend = registry.Lookup("lab", "SampleDb");
        _service = new(_backend, _logger, registry);
    }

    public void Dispose() => _logger.Dispose();

    [Theory]
    [InlineData("outgoing", "get_dependencies")]
    [InlineData(" OuTGoing ", "get_dependencies")]
    [InlineData("Incoming", "get_callers")]
    [InlineData("Callees", "get_callees")]
    [InlineData("CALLERS", "get_callers")]
    [InlineData("Both", "get_dependencies")]
    public async Task DirectionSelectsCatalogOrModuleAnalysis(string direction, string tool)
    {
        await _service.InvokeAsync("get_dependencies", ctx =>
            CatalogTools.GetDependencies(ctx, "Sample", direction: direction));
        Assert.Equal(tool, ((ScalarValue)Assert.Single(_events.Items).Properties["tool_name"]).Value);
    }

    [Fact]
    public async Task OutgoingDepthKeepsGraphTraversal()
    {
        await _service.InvokeAsync("get_dependencies", ctx =>
            CatalogTools.GetDependencies(ctx, "Sample", direction: "OUTGOING", maxDepth: 2));
        Assert.Equal("get_dependency_graph", ((ScalarValue)Assert.Single(_events.Items).Properties["tool_name"]).Value);
        Assert.Equal(1, _reader.Reads);
    }

    [Theory]
    [InlineData(207, "Invalid column name 'X'.")]
    [InlineData(208, "Invalid object name 'dbo.T'.")]
    public async Task NoDefinitionPermissionSkipsAutomaticLookups(int number, string message)
    {
        Assert.Empty(await _backend.Services.Suggestions.GetSqlErrorSuggestionsAsync(number, message, "SELECT X FROM dbo.T", default));
        Assert.Equal(0, _reader.Reads);
    }

    [Fact]
    public async Task ResolveRejectsASiblingBeforeReadingCredentialsAndReportsTheBoundDatabase()
    {
        var config = SqlServerRouterTests.Parse(SqlServerRouterTests.Fixture);
        var registry = new ConnectionRegistry(config, "test.json", _reader, ToolResponse.GetSuccessPayloadLengthBytes);
        var service = new BoundTool(registry.Lookup("dev", "Main"), _logger, registry);

        var result = await service.InvokeAsync("find_objects", context =>
            CatalogTools.FindObjects(context, resolve: "Test.dbo.Items"));

        Assert.True(result.IsError);
        var error = JsonElement.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text!);
        Assert.Equal(ErrorCodes.ConfigInvalid, error.GetProperty("errorCode").GetString());
        Assert.Equal("database=Main", error.GetProperty("detail").GetString());
        Assert.Equal("Main", error.GetProperty("connectionContext").GetProperty("database").GetString());
        Assert.False(registry.Lookup("dev", "Test").HasServices);
        Assert.Equal(0, _reader.Reads);
    }

    [Fact]
    public async Task ErrorSuggestionsNeverFollowCrossDatabaseSelectPermissions()
    {
        var config = SqlServerRouterTests.Parse(SqlServerRouterTests.Fixture);
        var registry = new ConnectionRegistry(config, "test.json", _reader, ToolResponse.GetSuccessPayloadLengthBytes);
        var backend = registry.Lookup("dev", "Main");
        var metadata = backend.Services;
        Assert.True(backend.Options.Policy.AllowCrossDatabase);
        Assert.True(backend.Options.ConnectionPolicies["Test"].Has(SqlPermission.Select | SqlPermission.ViewDefinition));

        var columns = await metadata.Suggestions.GetSqlErrorSuggestionsAsync(207, "Invalid column name 'Bad'.",
            "SELECT Bad FROM Test.dbo.Items", default);
        Assert.Contains("Skipped column lookup for Test.dbo.Items", Assert.Single(columns));

        var service = new BoundTool(backend, _logger, registry);
        var failure = await service.SimulateAsync("run_readonly_query", () =>
            throw new SqlMcpException(ErrorCodes.SqlInvalidObject, "Invalid object name 'Test.dbo.Missing'.",
                sqlErrorNumber: 208));
        var json = JsonElement.Parse(Assert.IsType<TextContentBlock>(Assert.Single(failure.Content)).Text!);
        Assert.Equal(ErrorCodes.SqlInvalidObject, json.GetProperty("errorCode").GetString());
        Assert.Contains("find_objects", json.GetProperty("suggestions")[0].GetString());
        Assert.Equal(0, _reader.Reads);
        Assert.False(registry.Lookup("dev", "Test").HasServices);

        var local = await Assert.ThrowsAsync<SqlMcpException>(() =>
            metadata.Suggestions.GetSqlErrorSuggestionsAsync(208, "Invalid object name '[Main].[dbo].[Missing]'.", null, default));
        Assert.Equal(ErrorCodes.CredentialNotFound, local.ErrorCode);
        Assert.Equal(1, _reader.Reads);
    }

    [Fact]
    public async Task NoDefinitionPermissionAlsoSuppressesUnscopedFallback()
    {
        var suggestions = await _backend.Services.Suggestions.GetSqlErrorSuggestionsAsync(207, "Invalid column name 'X'.", null, default);
        Assert.Empty(suggestions);
        Assert.Equal(0, _reader.Reads);
    }

    [Fact]
    public async Task HealthSkipsColumnValidationWithoutDefinitionPermission()
    {
        var validation = await _backend.Services.TextSearchHealth.ValidateTextSearchTargetsAsync(true, default);
        var json = JsonSerializer.SerializeToElement(validation);
        Assert.True(json.GetProperty("skipped").GetBoolean());
        Assert.Equal(0, json.GetProperty("checkedTargetCount").GetInt32());
        Assert.Equal(0, _reader.Reads);
        var authorized = SqlServerRouterTests.Router().Lookup("dev", "Test").Services;
        var deniedByServer = await authorized.TextSearchHealth.ValidateTextSearchTargetsAsync(false, default);
        Assert.True(JsonSerializer.SerializeToElement(deniedByServer).GetProperty("skipped").GetBoolean());
    }

    [Fact]
    public async Task BatchValidatesAllOptionsBeforeStartingFirstItem()
    {
        MetadataBatchRequest[] invalid =
        [
            new("describe_table", Name: "T", Mode: "bad"),
            new("resolve_object", Name: "T", ObjectTypes: ["table", "bad"]),
            new("find_column", Column: "X", Cursor: "bad"),
            new("get_module_definition", Name: "P", Outline: true, Keyword: "X"),
            new("get_module_definition", Name: "P", StartLine: 2, EndLine: 1),
            new("get_module_definition", Name: "P", Occurrence: 0),
            new("compare_module_to_file", Name: "P", FilePath: Path.Combine(Path.GetTempPath(), "missing.sql"), DiffMode: "bad"),
            new("get_indexes", Name: "T", Column: "unused"),
            new("find_column", Column: "X", Schema: "Other.dbo")
        ];
        foreach (var last in invalid)
        {
            var ex = await Assert.ThrowsAsync<SqlMcpException>(() => _backend.Services.Batch.BatchMetadataAsync(
                [new("describe_table", Name: "SampleDb.dbo.T"), last], default));
            Assert.Contains("requests[1]", ex.Message);
            Assert.Equal(0, _reader.Reads);
        }
    }

    [Fact]
    public async Task ValidBatchPreservesColumnAliasAndSameDatabaseQualifiers()
    {
        var result = await _backend.Services.Batch.BatchMetadataAsync([
            new("find_column", Name: "ItemId"),
            new("get_indexes", Name: "[SampleDb].[dbo].[Item]"),
            new("describe_table", Schema: "SampleDb.dbo", Name: "Item", Mode: "full", IncludeTriggers: true),
            new("get_module_definition", Name: "Seed", StartLine: 2),
            new("resolve_object", Name: "Item", ObjectTypes: ["table"])
        ], default);
        var json = JsonSerializer.SerializeToElement(result, JsonResponse.Options);
        Assert.Equal(5, json.GetProperty("failed").GetInt32());
        Assert.True(json.GetProperty("parallel").GetBoolean());
        Assert.True(_reader.Reads > 0);
    }

    [Fact]
    public async Task DeploymentSchemaRejectsLegacyTargetsBeforeBinding()
    {
        var services = new ServiceCollection();
        await using var provider = services.BuildServiceProvider();
        const string name = "verify_deployment_set";
        var tool = ValidationTools.Definitions.Single(d => d.Policy.Name == name).Create(["lab"]);
        await using var server = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null),
            new McpServerOptions(), loggerFactory: null, serviceProvider: provider);
        foreach (var field in new[] { "tables", "modules", "configPatches" })
        {
            var args = new Dictionary<string, JsonElement>
            {
                ["connection"] = JsonSerializer.SerializeToElement("lab"),
                ["database"] = JsonSerializer.SerializeToElement("SampleDb"),
                [field] = JsonSerializer.SerializeToElement(new[] { new { name = "T", filePath = "ignored.sql", database = "SampleDb" } })
            };
            var request = new RequestContext<CallToolRequestParams>(server,
                new JsonRpcRequest { Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = name, Arguments = args })
                { Services = provider, MatchedPrimitive = tool };
            var result = await McpToolCallFilter.Apply((_, _) => throw new InvalidOperationException("Unexpected binding."))(request, default);
            Assert.True(result.IsError);
            Assert.Contains($"{field}[0].database", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        }
    }

    [Fact]
    public async Task DeploymentSetRejectsItemTargetsButKeepsMissingFilesLocal()
    {
        var api = _backend.Services;
        Task<object> Verify(DeploymentTableInput[]? tables, DeploymentModuleInput[]? modules)
            => api.Validation.VerifyDeploymentSetAsync(tables, modules, null, false, false, null, null, default);
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sql");
        await Assert.ThrowsAsync<SqlMcpException>(() => Verify([new("Other.dbo.T", path)], null));
        await Assert.ThrowsAsync<SqlMcpException>(() => Verify(null, [new("P", path, "Other.dbo")]));
        await Assert.ThrowsAsync<SqlMcpException>(() => Verify([new("T", path)], [new("Other.dbo.P", path)]));
        var result = JsonSerializer.SerializeToElement(await Verify([new("SampleDb.dbo.T", path)], [new("P", path, "SampleDb.dbo")]));
        Assert.Equal(2, result.GetProperty("count").GetInt32());
        Assert.Equal(0, _reader.Reads);
    }

    [Fact]
    public void PaginationPreservesTarget()
    {
        var query = CatalogService.BuildFindObjectsFilter("Item", null, null, null);
        var first = new ObjectMatchRow(1, "dbo", "ItemA", "U", "USER_TABLE",
            null, null, default, default, null, true, false, false, false, false);
        var page = _backend.Services.Catalog.BuildFindObjectsPage([first, first with { ObjectId = 2, ObjectName = "ItemB" }], query, 1, null, 0);
        var next = JsonSerializer.SerializeToElement(page, JsonResponse.Options).GetProperty("nextRequest");
        Assert.Equal("lab", next.GetProperty("connection").GetString());
        Assert.Equal("SampleDb", next.GetProperty("database").GetString());
    }

    [Fact]
    public void QueryPageIncludesTargetAndKeepsAdviceOutsideArguments()
    {
        var result = QueryResults.BuildReadonlyQueryResult([], [], true, null, "next", true, 0, [],
            1, 100, 1, 0, "maxRows", null, "SELECT 1", null, [], 1, connection: "mirror", database: "SampleDb");
        var json = JsonSerializer.SerializeToElement(result, JsonResponse.Options);
        var next = json.GetProperty("nextRequest");
        Assert.Equal("mirror", next.GetProperty("connection").GetString());
        Assert.Equal("SampleDb", next.GetProperty("database").GetString());
        Assert.Equal("next", next.GetProperty("cursor").GetString());
        Assert.False(next.TryGetProperty("requiresDeterministicOrder", out _));
        Assert.True(json.GetProperty("requiresDeterministicOrder").GetBoolean());
    }

    [Theory]
    [InlineData(ErrorCodes.SqlInvalidColumn, "find_objects", "column")]
    [InlineData(ErrorCodes.SqlInvalidObject, "find_objects", "resolve")]
    [InlineData(ErrorCodes.SqlInvalidType, "validate_tsql", "script")]
    [InlineData(ErrorCodes.SqlFunctionExecutionRestricted, "get_dependencies", "direction=callees")]
    public void RecoveryHintsUseCurrentToolAndArgument(string code, string tool, string argument)
    {
        var hint = Core.SqlErrorCatalog.BuildSqlErrorHint(code);
        Assert.Contains(tool, hint);
        Assert.Contains(argument, hint);
    }

    [Fact]
    public async Task UncertainTransactionKeepsRecoveryGuidanceAndRedactsNestedErrorFields()
    {
        var failure = TransactionOutcome.Unknown("rollback",
            new SqlMcpException(ErrorCodes.SqlGuardRejected, "failure Pwd=sample-private",
                errorDetails: new { failedBatchIndex = 2, reason = "Password=sample-private" }),
            new InvalidOperationException("cleanup Pwd=sample-private"));
        var reply = await _service.SimulateAsync("execute_dml", () => throw failure);
        Assert.True(reply.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(reply.Content)).Text!;
        Assert.DoesNotContain("sample-private", text);
        var payload = JsonElement.Parse(text);
        Assert.Equal(ErrorCodes.TransactionOutcomeUnknown, payload.GetProperty("errorCode").GetString());
        Assert.Contains("Do not retry", payload.GetProperty("hint").GetString());
        var details = payload.GetProperty("errorDetails");
        Assert.False(details.GetProperty("retryable").GetBoolean());
        Assert.False(details.GetProperty("rollbackConfirmed").GetBoolean());
        Assert.Equal(2, details.GetProperty("originalErrorDetails").GetProperty("failedBatchIndex").GetInt32());
        Assert.Contains("<redacted>", details.GetProperty("rollbackError").GetString());
        Assert.Equal(0, _reader.Reads);
    }

    [Fact]
    public async Task CompletedWriteIsNeverReclassifiedAsAnOversizeRead()
    {
        var text = new string('x', 600 * 1024);
        var body = new { transactionCommitted = true, items = new[] { text, text } };
        var result = await _service.SimulateAsync("deploy_tsql_script", () => Task.FromResult<object>(body));
        Assert.False(result.IsError);
        var value = JsonElement.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text!);
        Assert.True(value.GetProperty("transactionCommitted").GetBoolean());
        Assert.False(value.GetProperty("connectionContext").GetProperty("readOnly").GetBoolean());
        var batch = await _service.SimulateAsync("batch_metadata", () => Task.FromResult<object>(body));
        Assert.True(batch.IsError);
        var failure = JsonElement.Parse(Assert.IsType<TextContentBlock>(Assert.Single(batch.Content)).Text!);
        Assert.Equal(ErrorCodes.ResultTooLarge, failure.GetProperty("errorCode").GetString());
        Assert.Contains("Split the batch", failure.GetProperty("hint").GetString());
    }

    [Fact]
    public async Task WriteAuditOmitsSqlParametersAndExceptionText()
    {
        await _service.InvokeAsync("execute_procedure", ctx => WriteTools.ExecuteProcedure(ctx,
            "[demo].[Seed]", JsonSerializer.SerializeToElement(new { input = "PRIVATE_VALUE" })));
        await _service.InvokeAsync("execute_procedure", ctx => WriteTools.ExecuteProcedure(ctx, "demo.Seed; PRIVATE_VALUE"));
        await _service.InvokeAsync("execute_dml", ctx => WriteTools.ExecuteDml(ctx, "INSERT INTO dbo.Sample(Body) VALUES ('PRIVATE_VALUE')"));
        await _service.SimulateAsync("execute_dml", () => throw new Exception("PRIVATE_VALUE"));
        await _service.SimulateAsync("execute_dml", () => Task.FromResult<object>(new { value = "PRIVATE_VALUE" }));
        await _service.InvokeAsync("deploy_tsql_script", ctx => WriteTools.DeployTsqlScript(ctx, script: "SELECT 'PRIVATE_VALUE'"));
        var log = string.Join("\n", _events.Items.SelectMany(e => e.Properties).Select(p => p.ToString()));
        Assert.DoesNotContain("PRIVATE_VALUE", log);
        Assert.Contains("demo.Seed", log);
        Assert.Contains("EXECUTE", log);
        Assert.Contains("DML", log);
        Assert.Contains("DDL", log);
        Assert.All(_events.Items, e =>
        {
            Assert.False(e.Properties.ContainsKey("sql"));
            Assert.False(e.Properties.ContainsKey("error_message"));
        });
    }
}
