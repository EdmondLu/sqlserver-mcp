using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tools;

/// <summary>One stable tool catalog. Only parameter binding and authorization vary per request.</summary>
internal static class V4Tools
{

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
        foreach (var definition in DatabaseTools.Definitions.Concat(LowCodeTools.Definitions).Concat(ValidationTools.Definitions).Concat(CatalogTools.Definitions).Concat(QueryTools.Definitions).Concat(DiagnosticTools.Definitions))
        {
            if (!groups.Contains(definition.Policy.Group)) continue;
            Claim(definition.Policy.Name);
            builder.Services.AddSingleton<McpServerTool>(definition.Create(names));
        }

        // Transitional bindings for the remaining operations share the exact same policy table.
        var methods = typeof(V4Tools).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.IsDefined(typeof(McpServerToolAttribute)))
            .Append(typeof(SqlServerDeploymentTools).GetMethod("DeployTsqlScript")!);
        foreach (var method in methods.OrderBy(m => m.Name, StringComparer.Ordinal))
        {
            var policy = ToolPolicy.For(JsonNamingPolicy.SnakeCaseLower.ConvertName(method.Name));
            if (!groups.Contains(policy.Group)) continue;
            Claim(policy.Name);
            builder.Services.AddSingleton<McpServerTool>(sp =>
            {
                var tool = McpServerTool.Create(method, (object?)null, new McpServerToolCreateOptions
                {
                    Services = sp, Name = policy.Name, Metadata = [policy]
                });
                ToolSchema.Apply(tool, policy, names);
                return tool;
            });
        }
        if (!registered.SetEquals(ToolPolicy.All.Where(p => groups.Contains(p.Group)).Select(p => p.Name)))
            throw new InvalidOperationException("Tool bindings and active policies differ.");

        void Claim(string name)
        {
            if (!registered.Add(name)) throw new InvalidOperationException($"Duplicate tool binding: {name}");
        }
    }

    [McpServerTool(ReadOnly = false, Destructive = true), Description("Execute guarded INSERT, UPDATE or DELETE in a single database. Provide sql or an absolute sqlFile, not both. Default dryRun executes then rolls back. Triggers can have external side effects.")]
    public static Task<CallToolResult> ExecuteDml(SqlServerToolService service, string? sql = null,
        string? sqlFile = null, bool dryRun = true, CancellationToken cancellationToken = default)
        => service.RunBound("execute_dml", async m =>
        {
            if (string.IsNullOrWhiteSpace(sql) == string.IsNullOrWhiteSpace(sqlFile))
                throw V4Config.Invalid("Supply exactly one of sql and sqlFile.");
            if (!string.IsNullOrWhiteSpace(sqlFile))
            {
                if (!Path.GetExtension(sqlFile).Equals(".sql", StringComparison.OrdinalIgnoreCase))
                    throw V4Config.Invalid("sqlFile must be a .sql file.");
                sql = (await SqlFileTextDecoder.ReadSqlFileAsync(sqlFile, cancellationToken)).Text;
            }
            return await m.ExecuteDmlAsync(sql!, dryRun, cancellationToken);
        }, write: true);

    [McpServerTool(ReadOnly = false, Destructive = true), Description("Call an authorized schema.procedure with named parameters. Default rollbackOnly cannot undo external side effects or commits inside the procedure.")]
    public static Task<CallToolResult> ExecuteProcedure(SqlServerToolService service, string procedure,
        JsonElement? parameters = null, bool rollbackOnly = true, CancellationToken cancellationToken = default)
        => service.RunBound("execute_procedure",
            m => m.ExecuteProcedureAsync(procedure, parameters, rollbackOnly, cancellationToken), write: true, procedure: procedure);
}
