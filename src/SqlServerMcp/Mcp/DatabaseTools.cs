using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Extensions.FastReport;
using SqlServerMcp.Features.Diagnostics;
using SqlServerMcp.Features.Validation;

namespace SqlServerMcp.Mcp;

internal static class DatabaseTools
{
    internal static readonly ToolDefinition TestConnection = Probe(ConnectionProbeService.ProbeAsync);
    internal static readonly ToolDefinition ReplaceReport = new(ToolPolicy.ReplaceReport, ReplaceReportPayloadFragment);

    internal static readonly ToolDefinition[] Definitions =
    [
        TestConnection, new(ToolPolicy.List, ListConnections), new(ToolPolicy.Reload, ReloadConnection),
        ReplaceReport, new(ToolPolicy.CompareModules, CompareModules), new(ToolPolicy.CompareLocal, CompareLocalToDb)
    ];

    internal static ToolDefinition Probe(Func<ISingleRowQuery, CancellationToken, Task<ConnectionIdentity>> handler)
    {
        [McpServerTool(ReadOnly = true), Description("Test the SQL Server connection and return server, database, login, and database user.")]
        Task<CallToolResult> Invoke(RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
        {
            var call = ToolInvocation.Get(context, ToolPolicy.Probe);
            return call.RunAsync(() => handler(call.Target.Executor, cancellationToken));
        }

        return new(ToolPolicy.Probe, Invoke);
    }

    [McpServerTool(ReadOnly = true), Description("List active connections, database profiles, operations, timeouts and extensions without opening a database. If restartRequired is true, check restartReasons and restart MCP before using other tools.")]
    private static CallToolResult ListConnections(RequestContext<CallToolRequestParams> context)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.List);
        return call.OfflineResult(call.Lease.Summary());
    }

    [McpServerTool(ReadOnly = false, Destructive = false), Description("Invalidate cached credentials, connection pools and metadata. Also refreshes connections sharing credentials.")]
    private static CallToolResult ReloadConnection(RequestContext<CallToolRequestParams> context)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.Reload);
        var connection = call.Connection;
        var refreshedConnections = call.Lease.Registry.RefreshCredential(connection);
        return call.OfflineResult(new { reloaded = true, connection, refreshedConnections });
    }

    [McpServerTool(ReadOnly = true), Description("Build a report candidate entirely offline by replacing one unique Base64-encoded fragment in the original decompressed bytes, then creating a new canonical Base64/GZip value. XML is parsed only for validation and is never reserialized. The tool never connects to SQL Server and does not run FastReport.")]
    private static Task<CallToolResult> ReplaceReportPayloadFragment(
        RequestContext<CallToolRequestParams> context,
        [Description("Original ReportString text containing Base64 of GZip-compressed UTF-8 XML bytes.")] string originalReportStringBase64,
        [Description("Base64 of the exact non-empty decompressed byte fragment, which must occur exactly once.")] string originalFragmentBase64,
        [Description("Base64 of replacement bytes. Empty Base64 is allowed and removes the original fragment.")] string replacementFragmentBase64,
        [Description("Optional XML element local name that must occur exactly once after replacement.")] string? targetElementName = null,
        [Description("Optional attribute local name used with targetElementName.")] string? targetAttributeName = null,
        [Description("Optional exact attribute value used with targetAttributeName.")] string? targetAttributeValue = null,
        [Description("Optional complete target contract. When supplied, nextRequest.arguments is directly callable as generate_guarded_report_patch; the generator still performs all identifier/type validation offline.")] GuardedReportPatchTarget? patchTarget = null)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.ReplaceReport);
        var options = call.Response;
        return call.RunAsync(() => Task.FromResult(ReportReplacementService.Replace(
            options.Limits.MaxLobMb, options.Limits.MaxResultMb,
            value => ToolResponse.GetSuccessPayloadLengthBytes(value, options),
            originalReportStringBase64, originalFragmentBase64, replacementFragmentBase64,
            targetElementName, targetAttributeName, targetAttributeValue, patchTarget)));
    }

    [McpServerTool(ReadOnly = true), Description("Compare deployed SQL module definitions across databases or servers using connection/database and otherConnection/otherDatabase, without local files. Returns hashes, token/text matches and bounded original line diffs. Can ignore only the declared module name, preserving every body reference and literal. Does not prove behavioral equivalence or deployment history.")]
    private static Task<CallToolResult> CompareModules(
        RequestContext<CallToolRequestParams> context,
        [Description("Left module name.")] string name,
        [Description("Right module name.")] string otherName,
        [Description("Left schema in the current database.")] string schema = "dbo",
        [Description("Right schema in the current database.")] string otherSchema = "dbo",
        [Description("Ignore only the AST declaration name for match flags; original diff lines retain both names.")] bool ignoreDeclaredName = true,
        [Description("summary, compact (default), or full.")] string? diffMode = null,
        [Description("Maximum returned diff hunks, up to 50.")] int? maxHunks = null,
        [Description("Maximum returned diff lines per side, up to 1000.")] int? maxDiffLinesPerSide = null,
        CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.CompareModules);
        return call.RunAsync(() => ModuleCompareService.CompareAsync(call.Target, call.Other, schema, name,
            otherSchema, otherName, ignoreDeclaredName, diffMode, maxHunks, maxDiffLinesPerSide, cancellationToken),
            schema, name);
    }

    [McpServerTool(ReadOnly = true), Description("Compare via absolute filePath or list via absolute root (no diff). For procedures use kind=module (default) and omit includeDetails. " +
        "Only kind=table with filePath accepts includeDetails, includeDescriptions, maxTotalTokens or fields. " +
        "Use exactly one path on the MCP host. Discovery never opens SQL or selects a file. Verify the path and call again with filePath alone. " +
        "For module files use diffMode summary, compact or full.")]
    private static Task<CallToolResult> CompareLocalToDb(RequestContext<CallToolRequestParams> context,
        [Description("Target object name. A database qualifier must match the explicit target.")] string name,
        [Description("Exact absolute SQL file. Omit root and all search options.")] string? filePath = null,
        [Description("module or table. Tables require filePath.")] string kind = "module",
        [Description("Target schema. Defaults to dbo.")] string schema = "dbo",
        [Description("Absolute directory for module discovery only. Returns compared=false. Omit filePath and diff options.")] string? root = null,
        [Description("Discovery only. Include globs relative to root. Defaults to **/*.sql.")] string[]? patterns = null,
        [Description("Discovery only. Project-specific exclusions for this call.")] string[]? excludePatterns = null,
        [Description("Discovery only. Visible candidate limit, default 10, maximum 50.")] int? maxCandidates = null,
        [Description("Module file only. Context lines for the diff.")] int? contextLines = null,
        [Description("Module file only. summary, compact or full.")] string? diffMode = null,
        [Description("Module file only. Maximum diff hunks.")] int? maxHunks = null,
        [Description("Module file only. Maximum diff lines per side.")] int? maxDiffLinesPerSide = null,
        [Description("Table file only. Include models, differences and diagnostics.")] bool includeDetails = false,
        [Description("Table file only. Compare table and column descriptions.")] bool includeDescriptions = false,
        [Description("Table file only. Approximate output token limit.")] int? maxTotalTokens = null,
        [Description("Table file only. Select output fields.")] string[]? fields = null,
        CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.CompareLocal);
        return call.RunAsync(() =>
        {
            var options = call.Target.Options;
            var (_, resolvedSchema, resolvedName) = options.ResolveQualifiedObject(options.Database, schema, name);
            var path = LocalComparisonInput.Validate(kind, filePath, root, resolvedSchema, resolvedName,
                context.Params!.Arguments!.Keys);
            if (root is not null)
                return Task.FromResult(LocalFileDiscovery.Discover(path, resolvedSchema, resolvedName,
                    patterns, excludePatterns, maxCandidates, cancellationToken));

            return LocalCompareService.CompareFileAsync(call.Target.Services.LocalComparison, resolvedSchema, resolvedName, path,
                kind, contextLines, diffMode, maxHunks, maxDiffLinesPerSide, includeDetails, includeDescriptions,
                maxTotalTokens, fields, cancellationToken);
        }, schema, name);
    }
}
