using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;
using SqlServerMcp.Core;
using SqlServerMcp.Mcp;
using SqlServerMcp.Runtime;

namespace SqlServerMcp.Tests;

// For handler-level tests that inject a fixed backend or log sink. The process tests
// separately exercise real SDK binding, credential scope and authorization.
internal sealed class BoundTool(TargetRuntime target, ILogger logger, ConnectionRegistry? registry = null)
{
    internal Task<CallToolResult> SimulateAsync(string name, Func<Task<object>> action) =>
        InvokeAsync(name, context => ToolInvocation.Get(context, ToolPolicy.For(name)).RunAsync(action));

    public async Task<CallToolResult> InvokeAsync(string name,
        Func<RequestContext<CallToolRequestParams>, Task<CallToolResult>> action)
    {
        await using var server = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null),
            new McpServerOptions());
        var context = new RequestContext<CallToolRequestParams>(server,
            new JsonRpcRequest { Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = name });
        using var lease = new RuntimeCatalog.RequestLease(registry ?? SqlServerRouterTests.Router(), "test", [], () => { });
        ToolInvocation.Bind(context, ToolPolicy.For(name), lease, target, null, logger);
        try { return await action(context); }
        finally { ToolInvocation.Unbind(context); }
    }
}
