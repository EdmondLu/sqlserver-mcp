using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SqlServerMcp.Core;

namespace SqlServerMcp.Mcp;

internal static class LowCodeTools
{
    internal static readonly ToolDefinition[] Definitions =
    [
        new(ToolPolicy.For("search_config_text"), SearchConfigText),
        new(ToolPolicy.For("verify_config_patch_file"), VerifyConfigPatchFile),
        new(ToolPolicy.For("inspect_lowcode_page"), InspectLowcodePage),
        new(ToolPolicy.For("trace_lowcode_references"), TraceLowcodeReferences),
    ];

    [McpServerTool(ReadOnly = true), Description("Search low-code configuration text, keys and labels by keyword in enabled extensions. For a known menu or form use inspect_lowcode_page.")]
    internal static Task<CallToolResult> SearchConfigText(
        RequestContext<CallToolRequestParams> context,
        [Description("Keyword text. Space-separated terms are matched independently.")] string keyword,
        [Description("Optional configured text search profile name. When omitted, all enabled profiles are searched.")] string? profile = null,
        [Description("Maximum matches to return; capped by server config.")] int? limit = null,
        [Description("Include full configured search target metadata in the response. Defaults to false to keep results compact.")] bool includeTargets = false,
        [Description("When true, only return rows whose usable/enabled/active-style column is true. Targets without such a column ignore this filter.")] bool usableOnly = false,
        [Description("Opaque pagination cursor returned by a previous search_config_text call.")] string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("search_config_text"));
        return call.RunAsync(() => call.Target.Services.LowCode.SearchConfigTextAsync(
            keyword, profile, limit, includeTargets, usableOnly, cursor, cancellationToken));
    }

    [McpServerTool(ReadOnly = true), Description("Parse a local UI/configuration UPDATE patch and verify its current database state using only allow-listed textSearch targets and parameterized read-only lookups.")]
    internal static Task<CallToolResult> VerifyConfigPatchFile(
        RequestContext<CallToolRequestParams> context,
        [Description("Absolute local .sql patch file path.")] string filePath,
        [Description("Optional textSearch profile used to restrict allowed targets.")] string? profile = null,
        [Description("Include bounded current and expected text values. Defaults to hashes and lengths only.")] bool includeValues = false,
        CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("verify_config_patch_file"));
        return call.RunAsync(() => call.Target.Services.LowCode.VerifyConfigPatchFileAsync(
            filePath, profile, includeValues, cancellationToken));
    }

    [McpServerTool(ReadOnly = true), Description("Inspect pageRef (dep:form:123, dyncui:Page). For an overview omit fields and detailLevel. " +
        "Use auto (default), full or focused (DyncUI + fields only). Check approval.mappings for DEP approval. " +
        "Also accepts dep:query:456, menu:CODE or a returned pageRef. With auto, DyncUI fields select columns and linked scripts. " +
        "Verify source fields, column and argument positions. Check coverage. Static links do not prove execution.")]
    internal static Task<CallToolResult> InspectLowcodePage(RequestContext<CallToolRequestParams> context,
        [Description("dep:form:<number>, dep:query:<number>, menu:<code/route/name>, dyncui:<pageName> or a returned pageRef.")] string pageRef,
        [Description("Optional dep or dyncui. Omit when pageRef specifies the framework.")] string? framework = null,
        CancellationToken cancellationToken = default,
        [Description("1-32 exact, case-sensitive DyncUI field names (up to 256 characters each). " +
            "Filters bindings before the limit of 100 per configuration. Check bindingStatus separately for page and controls.")]
        string[]? fields = null,
        [Description("auto focuses on requested DyncUI fields. focused requires DyncUI fields. full keeps all page evidence and still applies the binding filter.")]
        string? detailLevel = null)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("inspect_lowcode_page"));
        return call.RunAsync(() => call.Target.Services.LowCode.InspectLowcodePageAsync(
            pageRef, framework, cancellationToken, fields, detailLevel));
    }

    [McpServerTool(ReadOnly = true), Description("Which DEP/DyncUI pages reference a field, table or procedure? Search across frameworks, then inspect_lowcode_page by pageRef. Check usable and incomplete.")]
    internal static Task<CallToolResult> TraceLowcodeReferences(RequestContext<CallToolRequestParams> context,
        [Description("Literal name or text. Do not add SQL LIKE wildcards.")] string keyword,
        [Description("Optional dep or dyncui. Omit to search both when enabled.")] string? framework = null,
        int limit = 20, CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("trace_lowcode_references"));
        return call.RunAsync(() => call.Target.Services.LowCode.TraceLowcodeReferencesAsync(
            keyword, framework, limit, cancellationToken));
    }
}
