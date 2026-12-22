using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SqlServerMcp.Configuration;

namespace SqlServerMcp.Tools;

[McpServerToolType]
public static class SqlServerDeploymentTools
{
    public static IMcpServerBuilder ConfigureServerTools(IMcpServerBuilder builder, SqlServerMcpOptions options)
    {
        IEnumerable<Type> toolTypes = GetRegisteredToolTypes(options);
        return builder.WithTools(toolTypes);
    }

    public static Type[] GetRegisteredToolTypes(SqlServerMcpOptions options)
    {
        return options.Deployment.IsEnabled
            ? [typeof(SqlServerMcpTools), typeof(SqlServerDeploymentTools)]
            : [typeof(SqlServerMcpTools)];
    }

    [McpServerTool(Name = "deploy_tsql_script", ReadOnly = false, Destructive = false, Idempotent = false)]
    [Description("Deploy guarded T-SQL programmable modules (PROCEDURE, FUNCTION, VIEW, table/view DML TRIGGER), user-defined table types (CREATE TYPE AS TABLE with paired IF EXISTS DROP), and non-destructive additive schema DDL (CREATE TABLE, ALTER TABLE ADD/ALTER COLUMN/DROP CONSTRAINT, CREATE/ALTER/DROP INDEX, sp_refreshview, sp_*extendedproperty) to an explicitly whitelisted test/development database. Runs all GO batches atomically in one transaction with automatic pre-deployment backup snapshots. Only the primary backend can deploy. Read-only backends are never eligible, including dry runs.")]
    public static Task<CallToolResult> DeployTsqlScript(
        SqlServerToolService service,
        [Description("Required target writable database name from deployment.writableDatabases (for example AppDb_Dev or AppDb_Test).")] string database,
        [Description("Absolute path to a local .sql file (auto-detects UTF-8 BOM, UTF-8, GBK/GB18030, or UTF-16 BOM). Provide either filePath or script.")] string? filePath = null,
        [Description("Inline T-SQL script text when not deploying from filePath. Provide either filePath or script.")] string? script = null,
        [Description("When true, runs AST guard validation and inspects target database objects without executing DDL or writing backups.")] bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        return service.DeployTsqlScriptAsync(database, filePath, script, dryRun, cancellationToken);
    }
}
