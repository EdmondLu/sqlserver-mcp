using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Features.Writes;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Mcp;

internal static class WriteTools
{
    internal static readonly ToolDefinition[] Definitions =
    [
        new(ToolPolicy.For("deploy_tsql_script"), DeployTsqlScript),
        new(ToolPolicy.For("execute_dml"), ExecuteDml),
        new(ToolPolicy.For("execute_procedure"), ExecuteProcedure),
    ];

    [McpServerTool(Name = "deploy_tsql_script", ReadOnly = false, Destructive = true, Idempotent = false)]
    [Description("Deploy authorized SQL modules and controlled table changes. Preview by default. Use explicit dryRun=false to execute with snapshots and one transaction.")]
    internal static Task<CallToolResult> DeployTsqlScript(
        RequestContext<CallToolRequestParams> context,
        [Description("Absolute path to a local .sql file (auto-detects UTF-8 BOM, UTF-8, GBK/GB18030, or UTF-16 BOM). Provide either filePath or script.")] string? filePath = null,
        [Description("Inline T-SQL script text when not deploying from filePath. Provide either filePath or script.")] string? script = null,
        [Description("When true (default), runs AST guard validation and inspects target database objects without executing DDL or writing backups.")] bool dryRun = true,
        CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("deploy_tsql_script"));
        return call.RunAsync(() => call.Target.Metadata.Deployment.DeployTsqlScriptAsync(
            call.Target.Options.Database, filePath, script, dryRun, cancellationToken),
            sql: script, deploymentPreview: dryRun);
    }

    [McpServerTool(ReadOnly = false, Destructive = true), Description("Execute guarded INSERT, UPDATE or DELETE in a single database. Provide sql or an absolute sqlFile, not both. Default dryRun executes then rolls back. Triggers can have external side effects.")]
    internal static Task<CallToolResult> ExecuteDml(RequestContext<CallToolRequestParams> context, string? sql = null,
        string? sqlFile = null, bool dryRun = true, CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("execute_dml"));
        return call.RunAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(sql) == string.IsNullOrWhiteSpace(sqlFile))
                throw V4Config.Invalid("Supply exactly one of sql and sqlFile.");
            if (!string.IsNullOrWhiteSpace(sqlFile))
            {
                if (!Path.GetExtension(sqlFile).Equals(".sql", StringComparison.OrdinalIgnoreCase))
                    throw V4Config.Invalid("sqlFile must be a .sql file.");
                sql = (await SqlFileTextDecoder.ReadSqlFileAsync(sqlFile, cancellationToken)).Text;
            }
            return await call.Target.Metadata.GuardedData.ExecuteDmlAsync(sql!, dryRun, cancellationToken);
        });
    }

    [McpServerTool(ReadOnly = false, Destructive = true), Description("Call an authorized schema.procedure with named parameters. Default rollbackOnly cannot undo external side effects or commits inside the procedure.")]
    internal static Task<CallToolResult> ExecuteProcedure(RequestContext<CallToolRequestParams> context, string procedure,
        JsonElement? parameters = null, bool rollbackOnly = true, CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("execute_procedure"));
        return call.RunAsync(() => call.Target.Metadata.GuardedData.ExecuteProcedureAsync(
            procedure, parameters, rollbackOnly, cancellationToken), procedure: procedure);
    }
}
