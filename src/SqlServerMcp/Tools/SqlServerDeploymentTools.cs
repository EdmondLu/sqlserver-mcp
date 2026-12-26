using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SqlServerMcp.Tools;

[McpServerToolType]
public static class SqlServerDeploymentTools
{
    [McpServerTool(Name = "deploy_tsql_script", ReadOnly = false, Destructive = true, Idempotent = false)]
    [Description("Deploy authorized SQL modules and controlled table changes. Preview by default. Use explicit dryRun=false to execute with snapshots and one transaction.")]
    public static Task<CallToolResult> DeployTsqlScript(
        SqlServerToolService service,
        [Description("Explicit writable target database.")] string database,
        [Description("Absolute path to a local .sql file (auto-detects UTF-8 BOM, UTF-8, GBK/GB18030, or UTF-16 BOM). Provide either filePath or script.")] string? filePath = null,
        [Description("Inline T-SQL script text when not deploying from filePath. Provide either filePath or script.")] string? script = null,
        [Description("When true (default), runs AST guard validation and inspects target database objects without executing DDL or writing backups.")] bool dryRun = true,
        CancellationToken cancellationToken = default)
    {
        return service.DeployTsqlScriptAsync(database, filePath, script, dryRun, cancellationToken);
    }
}
