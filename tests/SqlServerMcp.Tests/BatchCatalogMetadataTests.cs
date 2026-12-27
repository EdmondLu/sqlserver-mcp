using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Management;
using SqlServerMcp.Tools;

namespace SqlServerMcp.Tests;

public sealed class BatchCatalogMetadataTests : IDisposable
{
    // Inject lookup failures at the first I/O boundary. Never return a connection string.
    private sealed class OfflineReader : IWindowsCredentialReader
    {
        public int Attempts;
        public string Failure = ErrorCodes.ObjectNotFound;

        public WindowsCredential ReadGenericCredential(string target)
        {
            Interlocked.Increment(ref Attempts);
            throw new SqlMcpException(Failure, "Synthetic lookup failure.");
        }
    }

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("batch-catalog-");
    private readonly OfflineReader _reader = new();
    private readonly ServiceProvider _provider;
    private readonly McpServerTool _tool;

    public BatchCatalogMetadataTests()
    {
        var store = new ConfigStore(Path.Combine(_directory.FullName, "sample.json"));
        File.WriteAllText(store.FilePath, """
            {
              "configVersion":1,
              "profiles":{"data":{"permissions":["SELECT"]}},
              "connections":{"lab":{"server":"lab.invalid","credentialId":"unused",
                "databases":{"SampleDb":{"profile":"metadata-only"},"Other":{},"Restricted":{"profile":"data"}}}}
            }
            """);
        var runtime = new RuntimeCatalog(store, _reader);
        var services = new ServiceCollection();
        services.AddSingleton(runtime);
        services.AddScoped<SqlRequestRoute>();
        services.AddScoped(sp => sp.GetRequiredService<SqlRequestRoute>().Service);
        services.AddSingleton<ILogger>(_ => new LoggerConfiguration().CreateLogger());
        V4Tools.Register(services.AddMcpServer().ConfigureToolCallFilter(), runtime.Snapshot());
        _provider = services.BuildServiceProvider();
        _tool = _provider.GetServices<McpServerTool>().Single(t => t.ProtocolTool.Name == "batch_metadata");
    }

    public void Dispose()
    {
        _provider.Dispose();
        _directory.Delete(true);
    }

    private async Task<JsonElement> Call(object[] requests, bool error = false, string database = "SampleDb")
    {
        await using var scope = _provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await using var server = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null),
            new McpServerOptions(), loggerFactory: null, serviceProvider: services);
        var args = JsonSerializer.SerializeToElement(new { connection = "lab", database, requests })
            .Deserialize<Dictionary<string, JsonElement>>();
        var context = new RequestContext<CallToolRequestParams>(server,
            new JsonRpcRequest { Method = RequestMethods.ToolsCall },
            new CallToolRequestParams { Name = "batch_metadata", Arguments = args })
            { Services = services, MatchedPrimitive = _tool };
        var result = await McpToolCallFilter.Apply((req, ct) => _tool.InvokeAsync(req, ct))(context, default);
        var body = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.True(result.IsError == error, body);
        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    [Fact]
    public async Task RejectsInvalidLastItemBeforeStartingAnyLookup()
    {
        const string overview = "get_object_overview";
        const string dependencies = "get_dependencies";
        object[] invalid =
        [
            new { operation = overview },
            new { operation = dependencies, name = " " },
            new { operation = overview, name = "Other.dbo.T" },
            new { operation = dependencies, name = "T", schema = "Other.dbo" },
            new { operation = dependencies, name = "host.SampleDb.dbo.T" },
            new { operation = overview, name = new string('A', 129) },
            new { operation = overview, name = "T", direction = "both" },
            new { operation = overview, name = "T", includeTriggers = false },
            new { operation = dependencies, name = "T", includeColumns = false },
            new { operation = dependencies, name = "T", includeIndexes = true },
            new { operation = dependencies, name = "T", limit = 1 },
            new { operation = "describe_table", name = "T", includeDependencies = false },
            new { operation = "get_indexes", name = "T", direction = "both" }
        ];
        foreach (var item in invalid.Concat(new[] { "", "  ", "incoming", "callers", "callees", "other" }
            .Select(direction => new { operation = dependencies, name = "T", direction })))
        {
            var result = await Call([new { operation = overview, name = "T" }, item], error: true);
            Assert.Equal(ErrorCodes.ConfigInvalid, result.GetProperty("errorCode").GetString());
            Assert.Contains("requests[1]", result.GetProperty("message").GetString());
            Assert.Equal(1, result.GetProperty("errorDetails").GetProperty("index").GetInt32());
            Assert.Equal(0, _reader.Attempts);
        }
    }

    [Theory]
    [InlineData("connection")]
    [InlineData("database")]
    [InlineData("maxDepth")]
    [InlineData("includeTextMatches")]
    [InlineData("sql")]
    public async Task SchemaRejectsUndeclaredItemFields(string field)
    {
        var last = new Dictionary<string, object> { ["operation"] = "get_dependencies", ["name"] = "V", [field] = true };
        var result = await Call([new { operation = "get_indexes", name = "T" }, last], error: true);
        Assert.Contains($"requests[1].{field}", result.GetProperty("message").GetString());
        Assert.Equal(0, _reader.Attempts);
    }

    [Fact]
    public async Task EnforcesTheBatchLimitBeforeLookingUpMultipleObjects()
    {
        object[] requests = Enumerable.Range(0, 21)
            .Select(i => new { operation = "get_dependencies", name = $"dbo.V{i}", direction = "outgoing" })
            .ToArray();
        var rejected = await Call(requests, error: true);
        Assert.Equal(ErrorCodes.ConfigInvalid, rejected.GetProperty("errorCode").GetString());
        Assert.Equal(0, _reader.Attempts);
        var accepted = await Call(requests[..20]);
        Assert.Equal(20, accepted.GetProperty("count").GetInt32());
        Assert.Equal(20, _reader.Attempts);
    }

    [Fact]
    public async Task BindingReportsInvalidSwitchTypeBeforeExecution()
    {
        var result = await Call([
            new { operation = "get_dependencies", name = "V" },
            new { operation = "get_object_overview", name = "T", includeDependencies = "invalid" }
        ], error: true);
        Assert.Equal(ErrorCodes.ConfigInvalid, result.GetProperty("errorCode").GetString());
        Assert.Equal("argument_binding", result.GetProperty("errorDetails").GetProperty("stage").GetString());
        Assert.Contains("[1].includeDependencies", result.GetProperty("detail").GetString());
        Assert.Equal(0, _reader.Attempts);
    }

    [Fact]
    public async Task RequiresViewDefinitionOnTheSelectedDatabase()
    {
        var result = await Call([new { operation = "get_dependencies", name = "T" }], error: true, database: "Restricted");
        Assert.Equal(ErrorCodes.SqlGuardRejected, result.GetProperty("errorCode").GetString());
        Assert.Equal(0, _reader.Attempts);
    }

    [Theory]
    [InlineData(ErrorCodes.ObjectNotFound)]
    [InlineData(ErrorCodes.SqlServerPermissionRequired)]
    public async Task MixedRequestsBindOnMetadataOnlyAndKeepIndexedRuntimeErrors(string failure)
    {
        _reader.Failure = failure;
        var result = await Call([
            new { operation = "get_object_overview", name = "[SampleDb].[demo].[Test Table]",
                includeColumns = false, includeIndexes = true, includeDependencies = false },
            new { operation = "get_dependencies", name = "V", schema = "SampleDb.demo", direction = " OutGoing " },
            new { operation = "get_indexes", name = "dbo.T" },
            new { operation = "get_object_overview", name = "P" },
            new { operation = "get_dependencies", name = "V", direction = "both" },
            new { operation = "get_dependencies", name = "P" }
        ]);
        Assert.Equal(6, result.GetProperty("failed").GetInt32());
        Assert.Equal(6, _reader.Attempts);
        Assert.True(result.GetProperty("parallel").GetBoolean());
        Assert.All(result.GetProperty("items").EnumerateArray(), (item, index) =>
        {
            Assert.Equal(index, item.GetProperty("index").GetInt32());
            Assert.Equal("SampleDb", item.GetProperty("database").GetString());
            Assert.False(item.GetProperty("ok").GetBoolean());
            Assert.Equal(failure, item.GetProperty("error").GetProperty("errorCode").GetString());
        });
    }
}
