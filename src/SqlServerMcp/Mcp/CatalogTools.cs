using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Features.Batch;

namespace SqlServerMcp.Mcp;

internal static class CatalogTools
{
    internal static readonly ToolDefinition[] Definitions =
    [
        new(ToolPolicy.For("find_objects"), FindObjects),
        new(ToolPolicy.For("describe_table"), DescribeTable),
        new(ToolPolicy.For("get_object_overview"), GetObjectOverview),
        new(ToolPolicy.For("profile_column"), ProfileColumn),
        new(ToolPolicy.For("search_sql_modules"), SearchSqlModules),
        new(ToolPolicy.For("get_module_definition"), GetModuleDefinition),
        new(ToolPolicy.For("get_dependencies"), GetDependencies),
        new(ToolPolicy.For("find_usage"), FindUsage),
        new(ToolPolicy.For("batch_metadata"), BatchMetadata),
    ];

    [McpServerTool(ReadOnly = true), Description("Locate SQL objects. Choose keyword/modifiedSince, column to find tables with that field, or resolve for one name and alternatives.")]
    internal static Task<CallToolResult> FindObjects(RequestContext<CallToolRequestParams> context,
        string? keyword = null, string? modifiedSince = null, string? column = null, string? resolve = null,
        string? schema = null, bool exact = true,
        [Description("Filter by table, view, procedure, function or trigger. Omit for all.")] string[]? objectTypes = null, int? limit = null,
        string? cursor = null, string? sortBy = null, CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("find_objects"));
        if ((column is not null ? 1 : 0) + (resolve is not null ? 1 : 0) +
            (keyword is not null || modifiedSince is not null ? 1 : 0) != 1)
            throw V4Config.Invalid("Choose one of keyword/modifiedSince, column, or resolve.");
        var catalog = call.Target.Services.Catalog;
        if (column is not null)
            return call.RunAsync(() => catalog.FindColumnAsync(column, exact, limit, cursor, cancellationToken),
                auditName: "find_column");
        if (resolve is not null)
            return call.RunAsync(() => catalog.ResolveObjectAsync(resolve, schema, objectTypes, limit, cancellationToken),
                schema, resolve, auditName: "resolve_object");
        return call.RunAsync(() => catalog.FindObjectsAsync(keyword, objectTypes, limit, cursor,
            cancellationToken, modifiedSince, sortBy));
    }

    [McpServerTool(ReadOnly = true), Description("Check columns, indexes and foreign keys without a storage or dependency lookup. Combine tables in batch_metadata. Use mode=compact for a short column list. Check columnSelection.missing for requested columns that were not found.")]
    internal static Task<CallToolResult> DescribeTable(
        RequestContext<CallToolRequestParams> context,
        [Description("Table or view name (optionally schema-qualified, e.g. dbo.TableName).")] string name,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Preset: compact (alias summary, one string per column), shape (default), write_contract, keys, performance, or full.")] string? mode = null,
        [Description("Optional column names to return. Existing names are returned even when other requested names are missing; see columnSelection in the response.")] string[]? columns = null,
        [Description("Override whether index metadata is included.")] bool? includeIndexes = null,
        [Description("Override whether primary key, unique, default, and check constraints are included.")] bool? includeConstraints = null,
        [Description("Override whether outgoing and incoming foreign keys are included.")] bool? includeForeignKeys = null,
        [Description("Override whether per-column default metadata is included.")] bool? includeDefaults = null,
        [Description("Override whether object and column descriptions are included.")] bool? includeDescriptions = null,
        CancellationToken cancellationToken = default,
        [Description("Case-insensitive substring, or whole-name wildcard pattern with * or %. Intersects columns.")] string? columnPattern = null,
        [Description("Include trigger metadata and events. Defaults to true only in full mode.")] bool? includeTriggers = null)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("describe_table"));
        return call.RunObjectAsync(schema, name, (s, n) => call.Target.Services.Tables.DescribeTableAsync(
            s, n, mode, columns, includeIndexes, includeConstraints, includeForeignKeys, includeDefaults,
            includeDescriptions, cancellationToken, columnPattern, includeTriggers));
    }

    [McpServerTool(ReadOnly = true), Description("Overview of a known SQL object: structure, dates, storage, triggers and dependencies. Use batch_metadata for multiple catalog-only overviews. Check incomplete and unavailableSections. For exact counts use run_readonly_query.")]
    internal static Task<CallToolResult> GetObjectOverview(
        RequestContext<CallToolRequestParams> context,
        [Description("Object name (optionally schema-qualified, e.g. dbo.ObjName).")] string name,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Include table/view column metadata.")] bool includeColumns = true,
        [Description("Include table/view index metadata.")] bool includeIndexes = true,
        [Description("Include incoming/outgoing dependency metadata.")] bool includeDependencies = true,
        CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("get_object_overview"));
        return call.RunObjectAsync(schema, name, (s, n) => call.Target.Services.Catalog.GetObjectOverviewAsync(
            s, n, includeColumns, includeIndexes, includeDependencies, cancellationToken));
    }

    [McpServerTool(ReadOnly = true), Description("Profile one column with NULL/empty counts, length statistics and distribution, values at the declared limit, optional format checks, and bounded samples.")]
    internal static Task<CallToolResult> ProfileColumn(
        RequestContext<CallToolRequestParams> context,
        [Description("Table or view name (optionally schema-qualified, e.g. dbo.TableName).")] string name,
        [Description("Column name.")] string column,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Optional format check: json, numeric, or csv.")] string? expectedFormat = null,
        [Description("Maximum sample values to return, from 0 to 20.")] int sampleLimit = 5,
        CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("profile_column"));
        return call.RunObjectAsync(schema, name, (s, n) => call.Target.Services.Catalog.ProfileColumnAsync(
            s, n, column, expectedFormat, sampleLimit, cancellationToken));
    }

    [McpServerTool(ReadOnly = true), Description("Search SQL module definitions by keyword and return snippets. Use get_module_definition with keyword/startLine for deeper inspection, or compare_local_to_db to confirm whether a local SQL file matches the database object.")]
    internal static Task<CallToolResult> SearchSqlModules(
        RequestContext<CallToolRequestParams> context,
        [Description("Keyword text to search in sys.sql_modules.definition.")] string keyword,
        [Description("Object types to include: view, procedure, function, trigger.")] string[]? objectTypes = null,
        [Description("Maximum modules to return.")] int? limit = null,
        [Description("Opaque pagination cursor returned by a previous search_sql_modules call.")] string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("search_sql_modules"));
        return call.RunAsync(() => call.Target.Services.Catalog.SearchSqlModulesAsync(keyword, objectTypes,
            limit, cursor, cancellationToken));
    }

    [McpServerTool(ReadOnly = true), Description("Read SQL logic. Check exit conditions and where later statements read from. Use outline=true alone for references. " +
        "Batch same-module ranges in batch_metadata. For a truncated line range, resume at selection.endLine + 1. " +
        "Use keywords for merged excerpts or startLine/endLine for a continuous range in a procedure, view, trigger or function.")]
    internal static Task<CallToolResult> GetModuleDefinition(RequestContext<CallToolRequestParams> context, string name, string schema = "dbo",
        string? keyword = null, string[]? keywords = null, int? startLine = null, int? endLine = null,
        int? contextLines = null, int? beforeLines = null, int? afterLines = null, int? maxMatches = null,
        int? occurrence = null, bool collapseOverlaps = true, bool includeLineNumbers = false,
        [Description("Return structure only. Omit keywords and line ranges.")] bool outline = false,
        [Description("Run temp table analysis only, ignoring all definition filters.")] bool analyzeTempTables = false,
        CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("get_module_definition"));
        return call.RunObjectAsync(schema, name, (s, n) => call.Target.Services.Modules.GetModuleDefinitionAsync(
            s, n, keyword, keywords, startLine, endLine, contextLines, beforeLines, afterLines, maxMatches, occurrence,
            collapseOverlaps, includeLineNumbers, cancellationToken, outline, analyzeTempTables),
            analyzeTempTables ? "analyze_module_temp_tables" : null);
    }

    [McpServerTool(ReadOnly = true), Description("Trace SQL dependencies of a known object. Use batch_metadata for multiple direct catalog lookups (both or outgoing). For callers, callees or a graph with maxDepth, use this tool.")]
    internal static Task<CallToolResult> GetDependencies(RequestContext<CallToolRequestParams> context, string name,
        string schema = "dbo", string direction = "both", int? maxDepth = null, int? limit = null,
        [Description("With both and no maxDepth, also scan incoming text references.")] bool includeTextMatches = false,
        string[]? objectTypes = null, CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("get_dependencies"));
        var mode = direction?.Trim().ToLowerInvariant();
        if (mode == "incoming") mode = "callers";
        if (mode is not ("outgoing" or "both" or "callers" or "callees"))
            throw V4Config.Invalid("direction must be incoming, outgoing, both, callers or callees.");
        var dependencies = call.Target.Services.Dependencies;
        if (maxDepth is not null)
            return call.RunObjectAsync(schema, name, (s, n) => dependencies.GetDependencyGraphAsync(
                s, n, mode == "outgoing" ? "callees" : mode, maxDepth.Value, limit, cancellationToken), "get_dependency_graph");
        return mode switch
        {
            "callers" => call.RunObjectAsync(schema, name, (s, n) =>
                dependencies.GetCallersAsync(s, n, objectTypes, limit, cancellationToken), "get_callers"),
            "callees" => call.RunObjectAsync(schema, name, (s, n) =>
                dependencies.GetCalleesAsync(s, n, limit, cancellationToken), "get_callees"),
            _ => call.RunObjectAsync(schema, name, (s, n) =>
                dependencies.GetDependenciesAsync(s, n, mode, cancellationToken, includeTextMatches))
        };
    }

    [McpServerTool(ReadOnly = true), Description("Literal usage discovery for a table, column, procedure, function, or token. Returns confirmed dependencies and ranked identifier, dynamic-SQL, text, comment, or regex matches with source locations, context, confidence, and stable pagination.")]
    internal static Task<CallToolResult> FindUsage(
        RequestContext<CallToolRequestParams> context,
        [Description("Object, column, or token name to search for.")] string name,
        [Description("Optional schema to prioritize two-part module matches.")] string? schema = null,
        [Description("Module object types to include: view, procedure, function, trigger.")] string[]? objectTypes = null,
        [Description("Match mode: exact_identifier, exact_text, contains, or regex. Omit for ranked matching that prioritizes confirmed dependencies and identifier matches.")] string? matchMode = null,
        [Description("Maximum matches to return on this page.")] int? limit = null,
        [Description("Opaque pagination cursor returned by a previous find_usage call.")] string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("find_usage"));
        return call.RunAsync(() =>
        {
            var source = call.Target.Services.Dependencies;
            if (matchMode?.Trim().ToLowerInvariant() is "regex" or "contains" or "exact_text")
                return source.FindUsageAsync(name, schema, objectTypes, matchMode, limit, cursor, cancellationToken);
            var options = call.Target.Options;
            var (_, s, n) = options.ResolveOptionalQualifiedObject(options.Database, schema, name);
            return source.FindUsageAsync(n, s, objectTypes, matchMode, limit, cursor, cancellationToken);
        }, schema, name);
    }

    [McpServerTool(ReadOnly = true), Description("Combine get_object_overview, get_dependencies, get_module_definition and describe_table in one database. Set connection and database once at the top. " +
        "Up to 20 parallel items. Dependencies are catalog only (both or outgoing). Overviews include columns, indexes and dependencies by default. " +
        "Also supports resolve_object, get_indexes, find_column, compare_module_to_file, compare_table_to_file and verify_config_patch_file.")]
    internal static Task<CallToolResult> BatchMetadata(
        RequestContext<CallToolRequestParams> context,
        [Description("Invalid input rejects the batch. Runtime errors stay per item. Example: " +
            """[{"operation":"get_object_overview","name":"dbo.T","includeDependencies":false},{"operation":"get_dependencies","name":"dbo.V","direction":"outgoing"}]""")]
        MetadataBatchRequest[] requests,
        CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("batch_metadata"));
        return call.RunAsync(() => call.Target.Services.Batch.BatchMetadataAsync(requests, cancellationToken));
    }
}
