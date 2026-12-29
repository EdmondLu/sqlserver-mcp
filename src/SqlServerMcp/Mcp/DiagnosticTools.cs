using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SqlServerMcp.Core;
using SqlServerMcp.Extensions.FastReport;
using SqlServerMcp.Features.Diagnostics;

namespace SqlServerMcp.Mcp;

internal static class DiagnosticTools
{
    internal static readonly ToolDefinition[] Definitions =
    [
        new(ToolPolicy.For("health_check"), HealthCheck),
        new(ToolPolicy.For("inspect_report_payload"), InspectReportPayload),
        new(ToolPolicy.For("compare_report_payloads"), CompareReportPayloads),
        new(ToolPolicy.For("generate_guarded_report_patch"), GenerateGuardedReportPatch),
    ];

    [McpServerTool(ReadOnly = true), Description("Return distinct mcpServerVersion and SQL Server product version/edition, config/runtime health, database permissions, server-level DMV SQL permissions, MCP policy, final blockers, and safely quoted administrator SQL suggestions that are never executed.")]
    private static Task<CallToolResult> HealthCheck(
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("health_check"));
        var target = call.Target;
        return call.RunAsync(() => HealthCheckService.CheckAsync(target.Options, target.TextSearch, target.Executor,
            (canView, ct) => target.Services.TextSearchHealth.ValidateTextSearchTargetsAsync(canView, ct), cancellationToken));
    }

    [McpServerTool(ReadOnly = true), Description("Inspect a FastReport-style ReportString offline as Base64 + GZip + UTF-8 XML. Reports hashes, BOM, XML declaration, exact CRLF/LF/CR counts, Base64 canonical/whitespace properties, root, and optional target-node uniqueness; it does not run FastReport or claim rendering validation.")]
    private static Task<CallToolResult> InspectReportPayload(
        RequestContext<CallToolRequestParams> context,
        [Description("Exact ReportString text containing Base64 of GZip-compressed UTF-8 XML bytes.")] string reportStringBase64,
        [Description("Optional XML element local name that must occur exactly once.")] string? targetElementName = null,
        [Description("Optional attribute local name used with targetElementName.")] string? targetAttributeName = null,
        [Description("Optional exact attribute value used with targetAttributeName.")] string? targetAttributeValue = null)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("inspect_report_payload"));
        var limits = call.Response.Limits;
        var reports = new ReportService(limits.MaxLobMb, limits.MaxResultMb);
        return call.RunAsync(() => Task.FromResult(reports.InspectReportPayload(
            reportStringBase64,
            targetElementName,
            targetAttributeName,
            targetAttributeValue)));
    }

    [McpServerTool(ReadOnly = true), Description("Compare original and candidate ReportString values offline at compressed and decompressed byte level. Optional Base64 byte fragments prove an exact single replacement; without that proof safeForGuardedPatch is false. FastReport rendering is not executed.")]
    private static Task<CallToolResult> CompareReportPayloads(
        RequestContext<CallToolRequestParams> context,
        [Description("Original ReportString Base64 + GZip value.")] string originalReportStringBase64,
        [Description("Candidate ReportString Base64 + GZip value.")] string candidateReportStringBase64,
        [Description("Optional XML element local name that must occur exactly once.")] string? targetElementName = null,
        [Description("Optional attribute local name used with targetElementName.")] string? targetAttributeName = null,
        [Description("Optional exact attribute value used with targetAttributeName.")] string? targetAttributeValue = null,
        [Description("Optional Base64 of the exact original decompressed byte fragment; must be supplied with replacementFragmentBase64.")] string? originalFragmentBase64 = null,
        [Description("Optional Base64 of the exact replacement decompressed byte fragment; must be supplied with originalFragmentBase64.")] string? replacementFragmentBase64 = null)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("compare_report_payloads"));
        var limits = call.Response.Limits;
        var reports = new ReportService(limits.MaxLobMb, limits.MaxResultMb);
        return call.RunAsync(() => Task.FromResult(reports.CompareReportPayloads(
            originalReportStringBase64,
            candidateReportStringBase64,
            targetElementName,
            targetAttributeName,
            targetAttributeValue,
            originalFragmentBase64,
            replacementFragmentBase64)));
    }

    [McpServerTool(ReadOnly = true), Description("Generate—but never execute—an auditable SQL patch for one Base64/GZip report column. Requires proof that the candidate is exactly one supplied raw-byte fragment replacement. @Apply=0 performs read-only preflight and returns before write locks or UPDATE; @Apply=1 rechecks under lock before updating. No writable MCP tool is added.")]
    private static Task<CallToolResult> GenerateGuardedReportPatch(
        RequestContext<CallToolRequestParams> context,
        [Description("Target schema as one simple identifier.")] string schema,
        [Description("Target table as one simple identifier.")] string table,
        [Description("Unique key column as one simple identifier.")] string keyColumn,
        [Description("Exact key value encoded according to keySqlType.")] string keyValue,
        [Description("Key type: nvarchar, varchar, int, bigint, or uniqueidentifier.")] string keySqlType,
        [Description("ReportString column as one simple identifier.")] string reportColumn,
        [Description("Exact report column type family: nvarchar or varchar.")] string reportColumnSqlType,
        [Description("Exact audited current ReportString Base64 + GZip value; embedded as the recovery preimage and old-value guard.")] string originalReportStringBase64,
        [Description("Exact candidate ReportString Base64 + GZip value; stored byte-for-byte if a human later enables and runs the generated script.")] string candidateReportStringBase64,
        [Description("Base64 of the exact non-empty byte fragment that must occur once in the original decompressed bytes.")] string originalFragmentBase64,
        [Description("Base64 of the exact replacement bytes; candidate decompressed bytes must equal the one raw-byte substitution exactly.")] string replacementFragmentBase64,
        [Description("Optional XML element local name that must occur exactly once in both payloads.")] string? targetElementName = null,
        [Description("Optional attribute local name used with targetElementName.")] string? targetAttributeName = null,
        [Description("Optional exact attribute value used with targetAttributeName.")] string? targetAttributeValue = null)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("generate_guarded_report_patch"));
        var limits = call.Response.Limits;
        var reports = new ReportService(limits.MaxLobMb, limits.MaxResultMb);
        return call.RunAsync(() => Task.FromResult(reports.GenerateGuardedReportPatch(
            schema,
            table,
            keyColumn,
            keyValue,
            keySqlType,
            reportColumn,
            reportColumnSqlType,
            originalReportStringBase64,
            candidateReportStringBase64,
            originalFragmentBase64,
            replacementFragmentBase64,
            targetElementName,
            targetAttributeName,
            targetAttributeValue)));
    }
}
