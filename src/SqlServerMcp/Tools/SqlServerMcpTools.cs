using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SqlServerMcp.Tools;

[McpServerToolType]
public static class SqlServerMcpTools
{
    [McpServerTool(ReadOnly = true), Description("Search low-code configuration text, keys and labels by keyword in enabled extensions. For a known menu or form use inspect_lowcode_page.")]
    public static Task<CallToolResult> SearchConfigText(
        SqlServerToolService service,
        [Description("Keyword text. Space-separated terms are matched independently.")] string keyword,
        [Description("Optional configured text search profile name. When omitted, all enabled profiles are searched.")] string? profile = null,
        [Description("Maximum matches to return; capped by server config.")] int? limit = null,
        [Description("Include full configured search target metadata in the response. Defaults to false to keep results compact.")] bool includeTargets = false,
        [Description("When true, only return rows whose usable/enabled/active-style column is true. Targets without such a column ignore this filter.")] bool usableOnly = false,
        [Description("Opaque pagination cursor returned by a previous search_config_text call.")] string? cursor = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.SearchConfigTextAsync(keyword, profile, limit, includeTargets, usableOnly, cursor, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Parse a local UI/configuration UPDATE patch and verify its current database state using only allow-listed textSearch targets and parameterized read-only lookups.")]
    public static Task<CallToolResult> VerifyConfigPatchFile(
        SqlServerToolService service,
        [Description("Absolute local .sql patch file path.")] string filePath,
        [Description("Optional textSearch profile used to restrict allowed targets.")] string? profile = null,
        [Description("Include bounded current and expected text values. Defaults to hashes and lengths only.")] bool includeValues = false,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.VerifyConfigPatchFileAsync(filePath, profile, includeValues, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Find configured pages or low-code entries that reference a table or view through allow-listed text-search targets.")]
    public static Task<CallToolResult> FindPageByTable(
        SqlServerToolService service,
        [Description("Table or view name, optionally schema-qualified.")] string name,
        [Description("Optional configured text-search profile.")] string? profile = null,
        [Description("Maximum configuration matches.")] int? limit = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.FindPageByTableAsync(name, profile, limit, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Find configured pages or low-code entries that reference a save procedure through allow-listed text-search targets.")]
    public static Task<CallToolResult> FindPageBySaveProcedure(
        SqlServerToolService service,
        [Description("Save procedure name, optionally schema-qualified.")] string name,
        [Description("Optional configured text-search profile.")] string? profile = null,
        [Description("Maximum configuration matches.")] int? limit = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.FindPageBySaveProcedureAsync(name, profile, limit, cancellationToken, database);
    }

}
