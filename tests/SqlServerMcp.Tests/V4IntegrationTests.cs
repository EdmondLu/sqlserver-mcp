using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Credentials;
using SqlServerMcp.Features.Diagnostics;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Management;
using SqlServerMcp.Mcp;
using SqlServerMcp.Runtime;

namespace SqlServerMcp.Tests;

public sealed partial class V4IntegrationTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("sql-mcp-tests-");
    private readonly ConfigStore _store;
    private readonly ManagementService _management;
    private readonly RuntimeCatalog _runtime;
    private readonly FailingReader _reader = new();
    private readonly ServiceProvider _provider;
    private readonly Dictionary<string, McpServerTool> _tools;
    private readonly LoggerConfiguration _logging = new();

    private sealed class FailingReader : IWindowsCredentialReader
    {
        public int Count;
        public SqlMcpException? Failure { get; set; }
        public WindowsCredential ReadGenericCredential(string target)
        {
            Interlocked.Increment(ref Count);
            throw Failure ?? new SqlMcpException(ErrorCodes.CredentialNotFound, "Test connection attempted.");
        }
    }

    private sealed class TestStore : IVaultKeyStore
    {
        private readonly Dictionary<Guid, byte[]> _keys = new();
        public void Create(Guid keyId, byte[] key) => _keys.Add(keyId, key.ToArray());
        public void Read(Guid keyId, byte[] destination) => _keys[keyId].CopyTo(destination, 0);
    }

    public V4IntegrationTests()
    {
        _store = new ConfigStore(Path.Combine(_directory.FullName, "config.json"));
        _management = new ManagementService(_store, new CredentialVault(_store.VaultPath, new TestStore()));
        _management.SaveConfig(SqlServerRouterTests.Parse(SqlServerRouterTests.Fixture), "new");
        _runtime = new RuntimeCatalog(_store, ToolResponse.GetSuccessPayloadLengthBytes, _reader);
        _provider = Build(_runtime);
        _tools = _provider.GetServices<McpServerTool>().ToDictionary(x => x.ProtocolTool.Name);
    }

    private ServiceProvider Build(RuntimeCatalog runtime)
    {
        var sc = new ServiceCollection();
        sc.AddSingleton(runtime);
        sc.AddSingleton<ILogger>(_ => _logging.CreateLogger());
        var builder = sc.AddMcpServer().ConfigureToolCallFilter();
        ToolCatalog.Register(builder, runtime.Snapshot());
        return sc.BuildServiceProvider();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _directory.Delete(true);
    }

    private async Task<CallToolResult> Invoke(string name, object arguments,
        CancellationToken cancellationToken = default,
        McpRequestHandler<CallToolRequestParams, CallToolResult>? terminal = null)
    {
        await using var scope = _provider.CreateAsyncScope();
        var tool = _tools[name];
        var services = scope.ServiceProvider;
        await using var server = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null),
            new McpServerOptions(), loggerFactory: null, serviceProvider: services);
        var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(arguments));
        var context = new RequestContext<CallToolRequestParams>(server,
            new JsonRpcRequest { Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = name, Arguments = args })
        { Services = services, MatchedPrimitive = tool };
        terminal ??= (req, ct) => tool.InvokeAsync(req, ct);
        try
        {
            return await McpToolCallFilter.Apply(terminal)(context, cancellationToken);
        }
        finally
        {
            Assert.DoesNotContain("SqlServerMcp.AuthorizedDatabase", context.Items.Keys);
        }
    }

    private async Task<JsonElement> Call(string name, object arguments, bool failed = false)
    {
        var result = await Invoke(name, arguments);
        var body = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.True(result.IsError == failed, body);
        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    [Fact]
    public void EveryRegisteredToolDeclaresTheCorrectScope()
    {
        foreach (var (name, tool) in _tools)
        {
            var schema = tool.ProtocolTool.InputSchema;
            var properties = schema.GetProperty("properties");
            var required = schema.TryGetProperty("required", out var keys)
                ? keys.EnumerateArray().Select(x => x.GetString()).ToArray() : [];
            Assert.False(properties.TryGetProperty("service", out _));
            Assert.False(properties.TryGetProperty("route", out _));
            if (name is "list_connections" or "inspect_report_payload" or "compare_report_payloads"
                or "replace_report_payload_fragment" or "generate_guarded_report_patch")
            {
                Assert.False(properties.TryGetProperty("database", out _));
                Assert.False(properties.TryGetProperty("connection", out _));
                continue;
            }
            Assert.Contains("connection", required);
            Assert.Equal(new[] { "dev", "live", "mirror" }, properties.GetProperty("connection")
                .GetProperty("enum").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(name != "reload_connection", required.Contains("database"));
            Assert.Equal(name == "compare_modules", required.Contains("otherConnection"));
            Assert.Equal(name == "compare_modules", required.Contains("otherDatabase"));
        }
        Assert.Equal(4, _tools.Keys.Count(name => ToolPolicy.For(name).Group == "fastreport"));
        Assert.Equal(4, _tools.Keys.Count(name => ToolPolicy.For(name).Group == "lowcode"));
        Assert.Contains("get_object_overview", _tools.Keys);
    }

    [Fact]
    public async Task RegisteredProbeKeepsTypedOpenFailuresWithoutBuildingLegacyServices()
    {
        _reader.Failure = SqlConnectionFailure.Create([18456, 4060], new Exception("synthetic-private-detail"));
        var body = await Call("test_connection", new { connection = "mirror", database = "Test" }, true);
        Assert.Equal(ErrorCodes.SqlConnectionFailed, body.GetProperty("errorCode").GetString());
        Assert.Equal(4060, body.GetProperty("sqlErrorNumber").GetInt32());
        Assert.Equal("database_unavailable", body.GetProperty("errorDetails").GetProperty("reason").GetString());
        Assert.DoesNotContain("synthetic-private-detail", body.GetRawText());
        Assert.DoesNotContain("VPN", body.GetRawText());
        Assert.False(_runtime.Current.Lookup("mirror", "Test").HasServices);
        Assert.Equal(1, _reader.Count);
        Assert.Equal(0, _runtime.Current.CachedCredentialCount);
    }

    [Fact]
    public async Task ProbeBindsOnceAndKeepsItsOwnGenerationThroughHotReload()
    {
        var first = _runtime.Current.Lookup("dev", "Test");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var definition = DatabaseTools.Probe(async (executor, ct) =>
        {
            Assert.Same(first.Executor, executor);
            entered.TrySetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            return await ConnectionProbeService.ProbeAsync(new CompiledTargetTests.ProbeRows(), ct);
        });
        _tools["test_connection"] = definition.Create(_runtime.Current.Names);
        var pending = Call("test_connection", new { connection = "dev", database = "Test" });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var state = _management.GetState();
            state.Config.Connections["dev"].Databases["Test"] = new DatabaseBinding();
            _management.SaveConfig(state.Config, state.Revision);
            using var lease = _runtime.Acquire();
            var current = lease.Registry.Lookup("dev", "Test");
            Assert.NotSame(first.Executor, current.Executor);
            Assert.True(current.Options.Policy.ReadOnly);
        }
        finally { resume.TrySetResult(); }

        var body = await pending;
        Assert.Equal("Test", body.GetProperty("databaseName").GetString());
        Assert.Equal("login", body.GetProperty("loginName").GetString());
        Assert.Equal("local", body.GetProperty("userName").GetString());
        Assert.Equal("node", body.GetProperty("serverName").GetString());
        Assert.Equal("guarded-deploy", body.GetProperty("connectionContext").GetProperty("profile").GetString());
        Assert.False(first.HasServices);
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public void QueryBudgetUsesTheLeasedFormatEvenWhenMetadataIsCreatedAfterReload()
    {
        var state = _management.GetState();
        state.Config.Limits.MaxResultMb = 1;
        state.Config.Response.Format = ResponseOptions.StructuredOnly;
        _management.SaveConfig(state.Config, state.Revision);
        using var prior = _runtime.Acquire();

        state = _management.GetState();
        state.Config.Response.Format = ResponseOptions.Dual;
        _management.SaveConfig(state.Config, state.Revision);
        using var current = _runtime.Acquire();

        var body = new { value = new string('x', 600_000) };
        var original = prior.Registry.Lookup("dev", "Test");
        Assert.False(original.HasServices);
        original.Services.Query.EnsureQueryResultBudget(body);
        var updated = current.Registry.Lookup("dev", "Test");
        var error = Assert.Throws<SqlMcpException>(() => updated.Services.Query.EnsureQueryResultBudget(body));
        Assert.Equal(ErrorCodes.ResultTooLarge, error.ErrorCode);
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task FilterPreservesCallerCancellationAndProtocolExceptionsAndReleasesTheBinding()
    {
        var args = new { connection = "dev", database = "Test" };
        using var stop = new CancellationTokenSource();
        var cancelled = new OperationCanceledException(stop.Token);
        var cancellation = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            Invoke("test_connection", args, stop.Token, (_, _) =>
            {
                stop.Cancel();
                throw cancelled;
            }));
        Assert.Same(cancelled, cancellation);

        var protocol = new McpProtocolException("fixture", McpErrorCode.InvalidParams);
        var failure = await Assert.ThrowsAsync<McpProtocolException>(() =>
            Invoke("test_connection", args, terminal: (_, _) => throw protocol));
        Assert.Same(protocol, failure);
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task CancelledProbeReturnsTheExistingTimeoutContractAndReleasesTheBinding()
    {
        using var stop = new CancellationTokenSource();
        var definition = DatabaseTools.Probe((executor, ct) =>
        {
            stop.Cancel();
            return ConnectionProbeService.ProbeAsync(executor, ct);
        });
        _tools["test_connection"] = definition.Create(_runtime.Current.Names);
        var result = await Invoke("test_connection", new { connection = "dev", database = "Test" }, stop.Token);
        Assert.True(result.IsError);
        var body = JsonSerializer.Deserialize<JsonElement>(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.Equal(ErrorCodes.SqlTimeout, body.GetProperty("errorCode").GetString());
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task ManagementTestUsesOnlyTheSavedRevisionAndPropagatesCancellation()
    {
        var state = _management.GetState();
        var stale = await Assert.ThrowsAsync<SqlMcpException>(() =>
            _management.TestAsync("dev", "Test", "outdated", default));
        Assert.Equal(ManagementConflict.Code, stale.ErrorCode);
        var wrongCase = await Assert.ThrowsAsync<SqlMcpException>(() =>
            _management.TestAsync("dev", "test", state.Revision, default));
        Assert.Equal(ErrorCodes.ConfigInvalid, wrongCase.ErrorCode);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _management.TestAsync("dev", "Test", state.Revision, new CancellationToken(true)));
        Assert.False(File.Exists(_store.VaultPath));
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task SavedProbeRefusesAnUnreadableVaultAndLeavesItUntouched()
    {
        var state = _management.GetState();
        byte[] invalid = [0x01, 0x02, 0x03];
        await File.WriteAllBytesAsync(_store.VaultPath, invalid);
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            _management.TestAsync("dev", "Test", state.Revision, default));
        Assert.Equal(ErrorCodes.CredentialReadFailed, error.ErrorCode);
        Assert.Equal("无法读取本地凭据，请检查凭据库是否可用。", error.Message);
        Assert.Null(error.Hint);
        Assert.Equal(invalid, await File.ReadAllBytesAsync(_store.VaultPath));
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task ManagementConnectionTestRecognizesMissingLocalCredentialsBeforeOpeningSql()
    {
        var error = await Assert.ThrowsAsync<SqlMcpException>(() => _management.TestAsync("dev", "Test", default));
        Assert.Equal(ErrorCodes.CredentialNotFound, error.ErrorCode);
        Assert.Contains("本地凭据", error.Message);
        Assert.DoesNotContain("shared", error.Message);
        Assert.DoesNotContain("VPN", error.Message);
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public void GuidanceMatchesEnabledToolsAndDatabaseExtensions()
    {
        string Instructions(string config) => ToolCatalog.Instructions(new ConnectionRegistry(
            SqlServerRouterTests.Parse(config), _store.FilePath, _reader, ToolResponse.GetSuccessPayloadLengthBytes));
        var configured = SqlServerRouterTests.Fixture.Replace("\"profile\":\"cross\"",
            "\"profile\":\"cross\",\"extensions\":[\"dep\"]");
        var enabled = Instructions(configured);
        Assert.Contains("inspect_lowcode_page", enabled);
        Assert.Contains("trace_lowcode_references", enabled);
        Assert.Contains("connection and database", enabled);
        Assert.Contains("batch_metadata", enabled);
        Assert.DoesNotContain("inspect_lowcode_page", Instructions(SqlServerRouterTests.Fixture));
        Assert.DoesNotContain("inspect_lowcode_page", Instructions(configured.Replace("\"lowcode\",", "")));
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public void DiscoveryExposesUsableExamplesAndBoundsEvenWithShortDescriptions()
    {
        var compare = _tools["compare_local_to_db"].ProtocolTool.Description!;
        Assert.Contains("omit includeDetails", compare[..Math.Min(155, compare.Length)]);
        var modes = compare[..Math.Min(235, compare.Length)];
        foreach (var term in new[] { "root", "filePath", "kind=module (default)", "kind=table",
                     "includeDetails", "includeDescriptions", "maxTotalTokens", "fields" })
            Assert.Contains(term, modes);

        var module = _tools["get_module_definition"].ProtocolTool.Description!;
        var navigation = module[..Math.Min(235, module.Length)];
        foreach (var term in new[] { "exit", "outline=true", "batch_metadata", "selection.endLine" })
            Assert.Contains(term, navigation);

        var batch = _tools["batch_metadata"].ProtocolTool.Description!;
        var preview = batch[..Math.Min(150, batch.Length)];
        Assert.Contains("get_object_overview", preview);
        Assert.Contains("get_dependencies", preview);
        Assert.Contains("get_module_definition", preview);
        var inspect = _tools["inspect_lowcode_page"].ProtocolTool;
        var description = inspect.Description!;
        Assert.Contains("dep:form:", description[..Math.Min(description.Length, 155)]);
        Assert.Contains("fields", description[..Math.Min(description.Length, 155)]);
        var levels = description[..Math.Min(description.Length, 235)];
        foreach (var term in new[] { "omit fields and detailLevel", "auto (default)", "full",
                     "focused", "DyncUI", "approval.mappings" })
            Assert.Contains(term, levels);
        var props = inspect.InputSchema.GetProperty("properties");
        Assert.Equal(new string?[] { "auto", "focused", "full", null },
            props.GetProperty("detailLevel").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        Assert.DoesNotContain(inspect.InputSchema.GetProperty("required").EnumerateArray(),
            field => field.GetString() == "detailLevel");
        Assert.Contains("menu:", props.GetProperty("pageRef").GetProperty("description").GetString());
        var fields = props.GetProperty("fields");
        Assert.Equal(1, fields.GetProperty("minItems").GetInt32());
        Assert.Equal(32, fields.GetProperty("maxItems").GetInt32());
        Assert.Equal("string", fields.GetProperty("items").GetProperty("type").GetString());
        Assert.Equal(256, fields.GetProperty("items").GetProperty("maxLength").GetInt32());
        foreach (var name in new[] { "run_readonly_query", "run_readonly_batch" })
        {
            var format = _tools[name].ProtocolTool.InputSchema.GetProperty("properties").GetProperty("rowFormat");
            Assert.Equal(new string?[] { "objects", "compact", "array", null },
                format.GetProperty("enum").EnumerateArray().Select(x => x.GetString()));
        }
        var check = _tools["validate_tsql"].ProtocolTool;
        Assert.Contains("summary", check.Description);
        Assert.Contains("full", check.Description);
    }

    [Theory]
    [InlineData("find_objects", "proc")]
    [InlineData("search_sql_modules", "P")]
    [InlineData("search_sql_modules", "table")]
    public async Task InvalidObjectTypesDoNotMasqueradeAsEmptySearchResults(string tool, string invalid)
    {
        var response = await Call(tool, new { connection = "dev", database = "Test", keyword = "Sample",
            objectTypes = new[] { "view", invalid } }, failed: true);
        Assert.Equal(ErrorCodes.ConfigInvalid, response.GetProperty("errorCode").GetString());
        Assert.Contains("procedure", response.GetProperty("message").GetString());
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task WriteToolsAdvertisePreviewDefaultsAndRequireExplicitDeploymentSchemas()
    {
        foreach (var (name, flag) in new[] { ("deploy_tsql_script","dryRun"), ("execute_dml","dryRun"),
            ("execute_procedure","rollbackOnly") })
        {
            var descriptor = _tools[name].ProtocolTool;
            Assert.False(descriptor.Annotations!.ReadOnlyHint);
            Assert.True(descriptor.InputSchema.GetProperty("properties").GetProperty(flag).GetProperty("default").GetBoolean());
        }
        await Call("deploy_tsql_script", new { connection = "dev", database = "Test", script = "CREATE TABLE Sample(ID int)" }, true);
        await Call("deploy_tsql_script", new { connection = "dev", database = "Test", script = "CREATE TABLE Other.Sample(ID int)" }, true);
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task CrossDatabasePlanChecksPermissionOnTheReferencedDatabase()
    {
        var snapshot = _management.GetState();
        snapshot.Config.Profiles.Add("read-data",new PermissionProfile { Permissions = ["SELECT"] });
        snapshot.Config.Profiles.Add("plan",new PermissionProfile
            { Permissions = ["SELECT","SHOWPLAN"], AllowCrossDatabase = true });
        snapshot.Config.Connections["dev"].Databases["Main"] = new DatabaseBinding { Profile = "plan" };
        snapshot.Config.Connections["dev"].Databases["History"] = new DatabaseBinding { Profile = "read-data" };
        _management.SaveConfig(snapshot.Config,snapshot.Revision);
        var bad = await Call("explain_query_plan",new {connection="dev",database="Main",
            sql="SELECT * FROM History.dbo.Example"},true);
        Assert.Equal(ErrorCodes.SqlGuardRejected,bad.GetProperty("errorCode").GetString());
        Assert.Equal(0,_reader.Count);
    }

    [Fact]
    public async Task SameCredentialRefreshLeavesUnrelatedPoolsAlone()
    {
        var reader = new SqlServerRouterTests.Credentials();
        var registry = SqlServerRouterTests.Router(reader);
        foreach(var name in registry.Names)
            await registry.Lookup(name, "Test").Executor.ReadConnectionStringAsync(default);
        Assert.Equal(2, reader.Reads);
        Assert.Equal(new[] {"dev","mirror"},registry.RefreshCredential("mirror"));
        Assert.NotNull(registry.Lookup("live","Test").Executor.CachedUserName);
        Assert.Null(registry.Lookup("dev","Test").Executor.CachedUserName);
        Assert.Null(registry.Lookup("mirror","Test").Executor.CachedUserName);
        foreach(var name in registry.Names)
            await registry.Lookup(name, "Test").Executor.ReadConnectionStringAsync(default);
        Assert.Equal(3, reader.Reads);
    }

    [Fact]
    public async Task DataTemplateVerifiesScriptFilesBeforeCredentials()
    {
        var state = _management.GetState();
        state.Config.Connections["dev"].Databases["Test"] = new DatabaseBinding { Profile = "data-test" };
        _management.SaveConfig(state.Config, state.Revision);
        var file = Path.Combine(_directory.FullName, "changes.sql");
        await File.WriteAllTextAsync(file, "DELETE dbo.Demo;");
        var result = await Call("execute_dml", new { connection = "dev", database = "Test", sqlFile = file }, true);
        Assert.Equal(ErrorCodes.SqlGuardRejected, result.GetProperty("errorCode").GetString());
        Assert.Equal(0, _reader.Count);
        await File.WriteAllTextAsync(file, "INSERT dbo.Demo (Id) VALUES (1),(2);");
        var accepted = await Call("execute_dml", new { connection = "dev", database = "Test", sqlFile = file }, true);
        Assert.Equal(ErrorCodes.CredentialNotFound, accepted.GetProperty("errorCode").GetString());
        Assert.Equal(1, _reader.Count);
    }

    [Fact]
    public async Task DiscoveryAndReloadAreOffline()
    {
        var result = await Call("list_connections", new { });
        Assert.Equal(3, result.GetProperty("connections").GetArrayLength());
        Assert.Single(result.GetProperty("nonReadOnly").EnumerateArray());
        Assert.DoesNotContain("credential", result.ToString(), StringComparison.OrdinalIgnoreCase);
        var refresh = await Call("reload_connection", new { connection = "dev" });
        Assert.False(refresh.TryGetProperty("connectionContext", out _));
        Assert.Equal(new[] { "dev", "mirror" }, refresh.GetProperty("refreshedConnections").Deserialize<string[]>());
        await Call("reload_connection", new { connection = "bogus" }, true);
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task InvalidScopesRejectBeforeDatabaseAccess()
    {
        await Call("compare_modules", new { name = "A", otherName = "B", connection = "dev", database = "Test", otherDatabase = "Test" }, true);
        await Call("compare_modules", new { name = "A", otherName = "B", connection = "dev", database = "Test", otherConnection = "live", otherDatabase = "Bad" }, true);
        await Call("run_readonly_query", new { sql = "SELECT 1", connection = "dev", database = "History" }, true);
        await Call("deploy_tsql_script", new { script = "CREATE TABLE dbo.A(i int)", connection = "live", database = "Test", dryRun = true }, true);
        await Call("execute_procedure", new { procedure = "dbo.p", connection = "live", database = "Test" }, true);
        await Call("execute_dml", new { sql = "INSERT dbo.A VALUES(1)", connection = "live", database = "Test" }, true);
        foreach (var tool in new[]{"profile_column","read_lob","get_query_store_summary","trace_lowcode_references",
            "run_readonly_batch","describe_query_result","search_config_text"})
            Assert.Throws<SqlMcpException>(() => _runtime.Snapshot().Authorize(tool,
                new Dictionary<string, JsonElement>{{"connection",JsonSerializer.SerializeToElement("dev")},
                    {"database",JsonSerializer.SerializeToElement("History")}}));
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task PreflightRejectsWholeBatchButExecutionErrorsStayLocal()
    {
        var invalid = await Call("batch_metadata", new
        {
            connection = "dev",
            database = "Test",
            requests = new[] { new { operation = "describe_table", name = "Test.dbo.A", database = "Test" } }
        }, true);
        Assert.Contains("requests[0].database", invalid.ToString());
        Assert.Contains("top level", invalid.GetProperty("hint").GetString());
        await Call("batch_metadata", new
        {
            connection = "dev",
            database = "Test",
            requests = new[] { new { operation = "get_indexes", name = "A" }, new { operation = "get_indexes", name = "History.dbo.B" } }
        }, true);
        Assert.Equal(0, _reader.Count);
        var result = await Call("batch_metadata", new
        {
            connection = "dev",
            database = "Test",
            requests = new[] { new { operation = "describe_table", name = "A" }, new { operation = "get_indexes", name = "B" } }
        });
        Assert.Equal(2, result.GetProperty("failed").GetInt32());
        Assert.True(result.GetProperty("parallel").GetBoolean());
        Assert.True(_reader.Count > 0);
    }

    [Fact]
    public async Task SavedRestrictionIsEnforcedBeforeNextToolWithoutRestart()
    {
        var state = _management.GetState();
        var prior = _runtime.Snapshot();
        state.Config.Connections["dev"].Databases["Test"] = new DatabaseBinding();
        _management.SaveConfig(state.Config, state.Revision);
        Assert.Throws<SqlMcpException>(() => _management.SaveConfig(state.Config, state.Revision));
        var res = await Call("deploy_tsql_script", new { connection = "dev", database = "Test", script = "CREATE TABLE dbo.T(id int)" }, true);
        Assert.Equal(ErrorCodes.DeploymentNotAllowed, res.GetProperty("errorCode").GetString());
        Assert.True(prior.Lookup("dev", "Test").Options.Policy.HasAnyDeployment);
        Assert.Equal(0, _reader.Count);
        File.WriteAllText(_store.FilePath, "{}");
        Assert.Throws<SqlMcpException>(() => _runtime.Snapshot());
    }

    [Fact]
    public void SameLengthEditCannotLeavePermissionsStale()
    {
        var before = _runtime.Snapshot();
        var time = File.GetLastWriteTimeUtc(_store.FilePath);
        var json = File.ReadAllText(_store.FilePath);
        var next = json.Replace("\"guarded-deploy\"", "\"module-deploy\" ");
        Assert.Equal(json.Length, next.Length);
        File.WriteAllText(_store.FilePath, next);
        File.SetLastWriteTimeUtc(_store.FilePath, time);
        var current = _runtime.Snapshot();
        Assert.NotEqual(before.Revision, current.Revision);
        Assert.False(current.Lookup("dev", "Test").Options.Policy.Has(SqlPermission.Trigger));
    }

    [Fact]
    public void StartupChangesAreNotSilentlyIgnored()
    {
        var state = _management.GetState();
        state.Config.Connections.Remove("dev");
        _management.SaveConfig(state.Config, state.Revision);
        Assert.Contains("Restart", Assert.Throws<SqlMcpException>(() => _runtime.Snapshot()).Message);
    }

    [Fact]
    public async Task CredentialRotationReachesAllSharedPools()
    {
        var vault = new CredentialVault(_store.VaultPath, new TestStore());
        var manager = new ManagementService(_store, vault);
        manager.SetCredential("shared", "demo", "synthetic-one");
        var runtime = new RuntimeCatalog(_store, ToolResponse.GetSuccessPayloadLengthBytes, vault);
        foreach (var name in new[] { "dev", "mirror" })
            Assert.Contains("synthetic-one", await runtime.Snapshot().Lookup(name, "Test").Executor.ReadConnectionStringAsync(default));
        manager.SetCredential("shared", "demo", "synthetic-new-value");
        foreach (var name in new[] { "dev", "mirror" })
            Assert.Contains("synthetic-new-value", await runtime.Snapshot().Lookup(name, "Test").Executor.ReadConnectionStringAsync(default));
        Assert.Throws<SqlMcpException>(() => manager.RemoveCredential("shared"));
        Assert.DoesNotContain("synthetic", File.ReadAllText(_store.FilePath));
        Assert.DoesNotContain("synthetic", JsonSerializer.Serialize(manager.GetState()));
    }

    [Fact]
    public async Task DiscoveryReportsBothRevisionsUntilRestartAndDoesNotAdvertiseStaleGrants()
    {
        var state = _management.GetState();
        state.Config.Connections.Remove("mirror");
        _management.SaveConfig(state.Config, state.Revision);
        var summary = await Call("list_connections", new { });
        Assert.True(summary.GetProperty("restartRequired").GetBoolean());
        Assert.Equal(state.Revision, summary.GetProperty("effectiveRevision").GetString());
        Assert.Equal(_management.GetState().Revision, summary.GetProperty("savedRevision").GetString());
        Assert.Empty(summary.GetProperty("connections").EnumerateArray());
        Assert.Empty(summary.GetProperty("nonReadOnly").EnumerateArray());
        var refusal = await Call("test_connection", new { connection = "dev", database = "Main" }, true);
        Assert.Equal(ErrorCodes.ConfigInvalid, refusal.GetProperty("errorCode").GetString());
        Assert.Equal(0, _reader.Count);
        var second = _management.GetState();
        second.Config.Connections["dev"].Databases["Test"] = new DatabaseBinding();
        _management.SaveConfig(second.Config, second.Revision);
        Assert.True((await Call("list_connections", new { })).GetProperty("restartRequired").GetBoolean());
        var refreshed = new RuntimeCatalog(_store, ToolResponse.GetSuccessPayloadLengthBytes, _reader);
        Assert.Equal(_management.GetState().Revision, refreshed.Snapshot().Revision);
    }

    [Fact]
    public async Task SameSizeVaultRewriteWithPreservedTimestampsInvalidatesCredentialCache()
    {
        var vault = new CredentialVault(_store.VaultPath, new TestStore());
        var manager = new ManagementService(_store, vault);
        manager.SetCredential("shared", "demo", "example-A");
        var oldBytes = File.ReadAllBytes(_store.VaultPath);
        manager.SetCredential("shared", "demo", "example-B");
        var newBytes = File.ReadAllBytes(_store.VaultPath);
        Assert.Equal(oldBytes.Length, newBytes.Length);
        File.WriteAllBytes(_store.VaultPath, oldBytes);
        var original = new FileInfo(_store.VaultPath);
        var modified = original.LastWriteTimeUtc;
        var created = original.CreationTimeUtc;
        var runtime = new RuntimeCatalog(_store, ToolResponse.GetSuccessPayloadLengthBytes, vault);
        var old = runtime.Snapshot();
        foreach (var name in new[] { "dev", "mirror" })
            Assert.Contains("example-A", await old.Lookup(name, "Test").Executor.ReadConnectionStringAsync(default));
        File.WriteAllBytes(_store.VaultPath, newBytes);
        File.SetLastWriteTimeUtc(_store.VaultPath, modified);
        Assert.Equal(modified, File.GetLastWriteTimeUtc(_store.VaultPath));
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            Assert.Equal(created, File.GetCreationTimeUtc(_store.VaultPath));
        var current = runtime.Snapshot();
        foreach (var name in new[] { "dev", "mirror" })
            Assert.Contains("example-B", await current.Lookup(name, "Test").Executor.ReadConnectionStringAsync(default));
    }

    [Fact]
    public void EmptyConfigPatchSetDoesNotRequireLowCode()
    {
        var registry = _runtime.Snapshot();
        var args = new Dictionary<string,JsonElement>
        {
            ["connection"] = JsonSerializer.SerializeToElement("dev"),
            ["database"] = JsonSerializer.SerializeToElement("Test"),
            ["configPatches"] = JsonSerializer.SerializeToElement(Array.Empty<object>())
        };
        registry.Authorize("verify_deployment_set", args);
        args["configPatches"] = JsonSerializer.SerializeToElement(new[] { new { filePath = "example.sql" } });
        Assert.Throws<SqlMcpException>(() => registry.Authorize("verify_deployment_set", args));
    }

    [Theory]
    [InlineData("structured_only")]
    [InlineData("dual")]
    public async Task EarlyRejectionsRespectResponseModeAndRealTarget(string format)
    {
        var state = _management.GetState();
        state.Config.Response.Format = format;
        _management.SaveConfig(state.Config, state.Revision);
        var missing = await Invoke("test_connection", new { connection = "live" });
        Assert.True(missing.IsError);
        Assert.Equal(format == "dual" ? 1 : 0, missing.Content.Count);
        Assert.False(missing.StructuredContent!.Value.TryGetProperty("connectionContext",out _));
        var denied = await Invoke("execute_dml", new { connection = "live", database = "Test", sql = "INSERT dbo.T VALUES (1)" });
        Assert.True(denied.IsError);
        var context = denied.StructuredContent!.Value.GetProperty("connectionContext");
        Assert.Equal("live",context.GetProperty("connection").GetString());
        Assert.Equal("Test",context.GetProperty("database").GetString());
        var invalid = await Invoke("health_check", new { connection="unknown", database="DB" });
        Assert.False(invalid.StructuredContent!.Value.TryGetProperty("connectionContext",out _));
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task RetiredSnapshotKeepsCredentialsUntilItsLastRequestFinishes()
    {
        var reader = new SqlServerRouterTests.Credentials();
        var runtime = new RuntimeCatalog(_store, ToolResponse.GetSuccessPayloadLengthBytes, reader);
        using var first = runtime.Acquire();
        using var second = runtime.Acquire();
        var connections = first.Registry.Lookup("dev","Test").Executor;
        await connections.ReadConnectionStringAsync(default);
        var state = _management.GetState();
        state.Config.Connections["dev"].Databases["Test"] = new DatabaseBinding();
        _management.SaveConfig(state.Config, state.Revision);

        using var next = runtime.Acquire();
        Assert.NotSame(first.Registry, next.Registry);
        Assert.True(next.Registry.Lookup("dev","Test").Options.Policy.ReadOnly);
        Assert.NotNull(connections.CachedUserName);
        first.Dispose();
        Assert.NotNull(connections.CachedUserName);
        second.Dispose();
        Assert.Null(connections.CachedUserName);
    }
}
