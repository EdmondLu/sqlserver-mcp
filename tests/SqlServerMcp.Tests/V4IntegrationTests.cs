using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Credentials;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Management;
using SqlServerMcp.Tools;

namespace SqlServerMcp.Tests;

public sealed class V4IntegrationTests : IDisposable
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
        public WindowsCredential ReadGenericCredential(string target)
        {
            Interlocked.Increment(ref Count);
            throw new SqlMcpException(ErrorCodes.CredentialNotFound, "Test connection attempted.");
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
        _runtime = new RuntimeCatalog(_store, _reader);
        _provider = Build(_runtime);
        _tools = _provider.GetServices<McpServerTool>().ToDictionary(x => x.ProtocolTool.Name);
    }

    private ServiceProvider Build(RuntimeCatalog runtime)
    {
        var sc = new ServiceCollection();
        sc.AddSingleton(runtime);
        sc.AddScoped<SqlRequestRoute>();
        sc.AddScoped(sp => sp.GetRequiredService<SqlRequestRoute>().Service);
        sc.AddSingleton<ILogger>(_ => _logging.CreateLogger());
        var builder = sc.AddMcpServer().ConfigureToolCallFilter();
        V4Tools.Register(builder, runtime.Snapshot());
        return sc.BuildServiceProvider();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _directory.Delete(true);
    }

    private async Task<JsonElement> Call(string name, object arguments, bool failed = false)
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
        var result = await McpToolCallFilter.Apply((req, ct) => tool.InvokeAsync(req, ct))(context, default);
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
            if (name == "list_connections" || V4Tools.IsReport(name))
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
        Assert.Equal(4, _tools.Keys.Count(V4Tools.IsReport));
        Assert.Equal(4, _tools.Keys.Count(V4Tools.IsLowCode));
        Assert.Contains("get_object_overview", _tools.Keys);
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
            await registry.Lookup(name, "Test").Connections.GetConnectionStringAsync(default);
        Assert.Equal(2, reader.Reads);
        Assert.Equal(new[] {"dev","mirror"},registry.RefreshCredential("mirror"));
        Assert.NotNull(registry.Lookup("live","Test").Connections.CachedUserName);
        Assert.Null(registry.Lookup("dev","Test").Connections.CachedUserName);
        Assert.Null(registry.Lookup("mirror","Test").Connections.CachedUserName);
        foreach(var name in registry.Names)
            await registry.Lookup(name, "Test").Connections.GetConnectionStringAsync(default);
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
        Assert.True(prior.Lookup("dev", "Test").Options.Policy!.HasAnyDeployment);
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
        Assert.False(current.Lookup("dev", "Test").Options.Policy!.Has(SqlPermission.Trigger));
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
        var runtime = new RuntimeCatalog(_store, vault);
        foreach (var name in new[] { "dev", "mirror" })
            Assert.Contains("synthetic-one", await runtime.Snapshot().Lookup(name, "Test").Connections.GetConnectionStringAsync(default));
        manager.SetCredential("shared", "demo", "synthetic-new-value");
        foreach (var name in new[] { "dev", "mirror" })
            Assert.Contains("synthetic-new-value", await runtime.Snapshot().Lookup(name, "Test").Connections.GetConnectionStringAsync(default));
        Assert.Throws<SqlMcpException>(() => manager.RemoveCredential("shared"));
        Assert.DoesNotContain("synthetic", File.ReadAllText(_store.FilePath));
        Assert.DoesNotContain("synthetic", JsonSerializer.Serialize(manager.GetState()));
    }
}
