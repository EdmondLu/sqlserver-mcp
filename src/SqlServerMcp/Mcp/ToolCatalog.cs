using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Mcp;

internal static class ToolCatalog
{
    private static readonly ToolDefinition[] Definitions =
    [
        .. DatabaseTools.Definitions,
        .. DiagnosticTools.Definitions,
        .. QueryTools.Definitions,
        .. CatalogTools.Definitions,
        .. ValidationTools.Definitions,
        .. LowCodeTools.Definitions,
        .. WriteTools.Definitions
    ];

    internal static string Instructions(ConnectionRegistry registry)
    {
        const string common = "Supply connection and database explicitly. No default or fallback. Use list_connections if unsure. " +
            "Read known procedure/view logic with get_module_definition. Combine independent metadata reads in batch_metadata. " +
            "Use run_readonly_query for data or exact counts. ";
        var pages = registry.Config.ToolGroups.Contains("lowcode") &&
            registry.Backends.Any(b => b.Options.Policy?.Extensions.Length > 0);
        return common + (pages
            ? "For page logic use inspect_lowcode_page with fields for specific DyncUI columns. For a known configuration row, a targeted SELECT may suffice. " +
              "Use trace_lowcode_references to find affected pages. "
            : "") + McpHost.ServerInstructions;
    }

    public static void Register(IMcpServerBuilder builder, ConnectionRegistry registry)
    {
        var groups = registry.Config.ToolGroups;
        var names = registry.Names;
        var registered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var definition in Definitions)
        {
            var policy = definition.Policy;
            if (!groups.Contains(policy.Group)) continue;
            if (!registered.Add(policy.Name) || !ReferenceEquals(policy, ToolPolicy.For(policy.Name)))
                throw new InvalidOperationException($"Duplicate or inconsistent tool binding: {policy.Name}");
            builder.Services.AddSingleton<McpServerTool>(definition.Create(names));
        }
        if (!registered.SetEquals(ToolPolicy.All.Where(p => groups.Contains(p.Group)).Select(p => p.Name)))
            throw new InvalidOperationException("Tool bindings and active policies differ.");
    }
}
