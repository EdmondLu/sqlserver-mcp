using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Management;
using SqlServerMcp.Tools;

namespace SqlServerMcp.Tests;

// Concurrent first-time SDK schema generation can expose the injected service as a required input.
// Isolate these fixtures from other catalog builders while transitional bindings remain.
[CollectionDefinition(nameof(V4ToolTestHost), DisableParallelization = true)]
public sealed class V4ToolTestCollection;

// Exercise the public catalog and its configured filter. Stop before opening a SQL connection.
internal sealed class V4ToolTestHost : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("v4-tool-tests-");
    private readonly MissingCredentialReader _reader = new();
    private readonly ServiceProvider _provider;

    internal RuntimeCatalog Runtime { get; }
    internal int CredentialReads => _reader.Reads;
    internal IReadOnlyDictionary<string, McpServerTool> Tools { get; }
    internal McpServerOptions Options => _provider.GetRequiredService<IOptions<McpServerOptions>>().Value;

    internal V4ToolTestHost(bool allowDeployment = false)
    {
        var store = new ConfigStore(Path.Combine(_directory.FullName, "config.json"));
        var profile = allowDeployment ? "guarded-deploy" : "readonly";
        File.WriteAllText(store.FilePath, $$"""
            {
              "configVersion": 1,
              "toolGroups": ["core", "lowcode", "fastreport"],
              "connections": {
                "lab": {
                  "server": "lab.invalid",
                  "credentialId": "missing-cred",
                  "databases": {
                    "MainDb": { "profile": "{{profile}}" },
                    "ArchiveDb": { "profile": "readonly" }
                  }
                }
              }
            }
            """);
        Runtime = new RuntimeCatalog(store, _reader);
        var catalog = Runtime.Snapshot();
        var services = new ServiceCollection();
        services.AddSingleton(Runtime);
        services.AddScoped<SqlRequestRoute>();
        services.AddScoped(sp => sp.GetRequiredService<SqlRequestRoute>().Service);
        services.AddSingleton<ILogger>(_ => new LoggerConfiguration().CreateLogger());
        var builder = services.AddMcpServer(options =>
        {
            options.ScopeRequests = true;
            options.ServerInstructions = V4Tools.Instructions(catalog);
        }).ConfigureToolCallFilter();
        V4Tools.Register(builder, catalog);
        _provider = services.BuildServiceProvider(validateScopes: true);
        Tools = _provider.GetServices<McpServerTool>().ToDictionary(tool => tool.ProtocolTool.Name);
    }

    internal async Task<JsonElement> CallAsync(string name, string arguments, bool error = false,
        McpRequestHandler<CallToolRequestParams, CallToolResult>? terminal = null, bool databaseTarget = true)
    {
        var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments)!;
        if (databaseTarget)
        {
            // Send both target fields on the wire, preserving deliberately invalid inputs.
            args.TryAdd("connection", JsonSerializer.SerializeToElement("lab"));
            args.TryAdd("database", JsonSerializer.SerializeToElement("MainDb"));
        }

        await using var scope = _provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await using var server = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null),
            new McpServerOptions(), loggerFactory: null, serviceProvider: services);
        var tool = Tools[name];
        var context = new RequestContext<CallToolRequestParams>(server,
            new JsonRpcRequest { Method = RequestMethods.ToolsCall },
            new CallToolRequestParams { Name = name, Arguments = args })
            { Services = services, MatchedPrimitive = tool };
        var filter = Assert.Single(Options.Filters.Request.CallToolFilters);
        terminal ??= (request, ct) => tool.InvokeAsync(request, ct);
        var result = await filter(terminal)(context, CancellationToken.None);
        var body = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.True(result.IsError == error, body);
        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    public void Dispose()
    {
        _provider.Dispose();
        _directory.Delete(recursive: true);
    }

    internal sealed class MissingCredentialReader : IWindowsCredentialReader
    {
        internal int Reads;

        public WindowsCredential ReadGenericCredential(string target)
        {
            Interlocked.Increment(ref Reads);
            throw new SqlMcpException(ErrorCodes.CredentialNotFound, $"Credential target '{target}' was not found.");
        }
    }
}
