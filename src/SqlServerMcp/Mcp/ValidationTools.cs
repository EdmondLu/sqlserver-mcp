using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SqlServerMcp.Core;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core.Validation;
using SqlServerMcp.Features.Validation;

namespace SqlServerMcp.Mcp;

internal static class ValidationTools
{
    internal static readonly ToolDefinition[] Definitions =
    [
        new(ToolPolicy.For("validate_tsql"), ValidateTsql),
        new(ToolPolicy.For("verify_deployment_set"), VerifyDeploymentSet),
    ];

    [McpServerTool(ReadOnly = true), Description("Check T-SQL without executing it. Supply script or filePath. detailLevel: summary (default) or full. For deployment checks use filePath + targetCheck=true.")]
    private static Task<CallToolResult> ValidateTsql(RequestContext<CallToolRequestParams> context,
        [Description("Inline T-SQL for static validation. Omit filePath.")] string? script = null,
        [Description("Absolute path to a .sql file. Required for targetCheck.")] string? filePath = null,
        bool targetCheck = false, string? sourceName = null,
        [Description("summary (default) or full. Static checks alone cannot confirm deployment readiness.")] string? detailLevel = null,
        string? diffMode = null, bool includeDiff = false, CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("validate_tsql"));
        if (string.IsNullOrWhiteSpace(script) == string.IsNullOrWhiteSpace(filePath) ||
            (targetCheck && string.IsNullOrWhiteSpace(filePath)))
            throw V4Config.Invalid("Provide script or filePath; targetCheck requires filePath.");
        var validation = call.Target.Metadata.Validation;
        if (targetCheck)
            return call.RunAsync(() => validation.ValidateDeploymentAsync(filePath!, detailLevel, diffMode,
                includeDiff, cancellationToken), auditName: "validate_deployment");
        if (!string.IsNullOrWhiteSpace(filePath))
            return call.RunAsync(() => validation.ValidateTsqlFileAsync(filePath, detailLevel, cancellationToken),
                auditName: "validate_tsql_file");
        return call.RunAsync(() => validation.ValidateTsqlScriptAsync(script!, sourceName, detailLevel, cancellationToken),
            auditName: "validate_tsql_script");
    }

    [McpServerTool(ReadOnly = true), Description("Verify tables, SQL modules, and allow-listed configuration patch files on one top-level connection and database. Split deployment sets by target. Returns deployed, not_deployed, partially_deployed, or definition_mismatch and defaults to differences only.")]
    private static Task<CallToolResult> VerifyDeploymentSet(
        RequestContext<CallToolRequestParams> context,
        [Description("Optional tables, each with name, absolute CREATE TABLE script filePath, and optional schema (defaults to dbo).")] DeploymentTableInput[]? tables = null,
        [Description("Optional SQL modules, each with name, absolute filePath, and optional schema (defaults to dbo).")] DeploymentModuleInput[]? modules = null,
        [Description("Optional allow-listed configuration patch SQL files.")] DeploymentConfigPatchInput[]? configPatches = null,
        [Description("Return only items that are not fully deployed/equivalent. Defaults to true.")] bool onlyMismatches = true,
        [Description("Include module diff and table/config details. Defaults to false.")] bool includeDiff = false,
        [Description("Approximate total response token budget. Defaults to 4000 and is capped.")] int? maxTotalTokens = null,
        [Description("Optional per-item fields to return; identifiers, kind, deploymentState, staticValidationState, warnings, and summary remain available by default.")] string[]? fields = null,
        CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("verify_deployment_set"));
        return call.RunAsync(() => call.Target.Metadata.Validation.VerifyDeploymentSetAsync(
            tables, modules, configPatches, onlyMismatches, includeDiff, maxTotalTokens, fields, cancellationToken));
    }
}
