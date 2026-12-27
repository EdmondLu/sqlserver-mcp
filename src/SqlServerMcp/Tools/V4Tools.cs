using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tools;

/// <summary>One stable tool catalog. Only parameter binding and authorization vary per request.</summary>
internal static class V4Tools
{
    private static readonly string[] Existing =
    [
        "TestConnection", "HealthCheck", "CompareModules", "GetQueryStoreSummary", "GetQueryStorePlan",
        "DescribeTable", "GetObjectOverview", "ProfileColumn", "SearchSqlModules", "FindUsage",
        "VerifyDeploymentSet", "RunReadonlyQuery", "RunReadonlyBatch", "ReadLob",
        "DescribeQueryResult", "BatchMetadata"
    ];
    private static readonly string[] Reports =
        ["InspectReportPayload", "CompareReportPayloads", "ReplaceReportPayloadFragment", "GenerateGuardedReportPatch"];
    private static readonly string[] LowCode = ["SearchConfigText", "VerifyConfigPatchFile"];
    internal static bool IsReport(string tool) => tool is "inspect_report_payload" or "compare_report_payloads"
        or "replace_report_payload_fragment" or "generate_guarded_report_patch";
    internal static bool IsLowCode(string tool) => tool is "search_config_text" or "verify_config_patch_file"
        or "inspect_lowcode_page" or "trace_lowcode_references";

    public static void Register(IMcpServerBuilder builder, ConnectionRegistry registry)
    {
        var groups = registry.Config.ToolGroups;
        var names = registry.Names;
        var methods = Existing.Concat(groups.Contains("lowcode") ? LowCode : [])
            .Concat(groups.Contains("fastreport") ? Reports : [])
            .Select(name => typeof(SqlServerMcpTools).GetMethod(name)!)
            .Concat(typeof(V4Tools).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.IsDefined(typeof(McpServerToolAttribute)))
                .Where(m => groups.Contains("lowcode") || m.Name is not ("InspectLowcodePage" or "TraceLowcodeReferences")))
            .Append(typeof(SqlServerDeploymentTools).GetMethod("DeployTsqlScript")!);
        foreach (var method in methods.OrderBy(m => m.Name, StringComparer.Ordinal))
            builder.Services.AddSingleton<McpServerTool>(sp => Create(method, names, sp));
    }

    private static McpServerTool Create(MethodInfo method, string[] names, IServiceProvider services)
    {
        var name = JsonNamingPolicy.SnakeCaseLower.ConvertName(method.Name);
        var tool = McpServerTool.Create(method, (object?)null, new McpServerToolCreateOptions
        {
            Services = services,
            Name = name
        });
        var descriptor = tool.ProtocolTool;
        if (IsReport(name) || name == "list_connections") return tool;
        var root = JsonNode.Parse(descriptor.InputSchema.GetRawText())!.AsObject();
        var properties = root["properties"]!.AsObject();
        var required = root["required"] is JsonArray a ? a : new JsonArray();
        void Target(string key, bool isConnection)
        {
            var field = new JsonObject
            {
                ["type"] = "string",
                ["minLength"] = 1,
                ["description"] = isConnection ? "Exact connection ID from list_connections." : "Physical database listed on this connection."
            };
            if (isConnection && names.Length > 0) field["enum"] = JsonSerializer.SerializeToNode(names);
            properties[key] = field;
            if (!required.Any(x => x?.GetValue<string>() == key)) required.Add(key);
        }
        Target("connection", true);
        if (name != "reload_connection") Target("database", false);
        if (name == "compare_modules")
        {
            Target("otherConnection", true);
            Target("otherDatabase", false);
        }
        if (root["required"] is null) root["required"] = required;
        root["additionalProperties"] = false;
        descriptor.InputSchema = JsonSerializer.SerializeToElement(root);
        if (name == "deploy_tsql_script")
            descriptor.Description = "Deploy a single-database module or controlled schema script. Requires explicit target and per-operation permissions, also for preview. Defaults to dryRun=true. Set false explicitly to apply changes.";
        return tool;
    }

    [McpServerTool(ReadOnly = true), Description("List active connections, database profiles, operations and extensions without opening a database. If restartRequired is true, check restartReasons and restart MCP before using other tools.")]
    public static CallToolResult ListConnections(SqlRequestRoute route) => route.Registry!.OfflineResult(route.Lease!.Summary());

    [McpServerTool(ReadOnly = false, Destructive = false), Description("Invalidate cached credentials, connection pools and metadata. Also refreshes connections sharing credentials.")]
    public static CallToolResult ReloadConnection(SqlRequestRoute route, string connection) =>
        route.Registry!.OfflineResult(new { reloaded = true, connection, refreshedConnections = route.Registry.RefreshCredential(connection) });

    [McpServerTool(ReadOnly = true), Description("Find objects by keyword or modifiedSince. Use column for column search or resolve for one object with similar-name suggestions.")]
    public static Task<CallToolResult> FindObjects(SqlServerToolService service,
        string? keyword = null, string? modifiedSince = null, string? column = null, string? resolve = null,
        string? schema = null, bool exact = true, string[]? objectTypes = null, int? limit = null,
        string? cursor = null, string? sortBy = null, string? database = null, CancellationToken cancellationToken = default)
    {
        if ((column is not null ? 1 : 0) + (resolve is not null ? 1 : 0) +
            (keyword is not null || modifiedSince is not null ? 1 : 0) != 1)
            throw V4Config.Invalid("Choose one of keyword/modifiedSince, column, or resolve.");
        if (column is not null)
            return SqlServerMcpTools.FindColumn(service, column, exact, limit, cursor, database, cancellationToken);
        if (resolve is not null)
            return SqlServerMcpTools.ResolveObject(service, resolve, schema, objectTypes, limit, database, cancellationToken);
        return SqlServerMcpTools.FindObjects(service, keyword, objectTypes, limit, cursor, database,
            cancellationToken, modifiedSince, sortBy);
    }

    [McpServerTool(ReadOnly = true), Description("Read a stored module, optionally narrowing by keyword, lines, outline, or analyzeTempTables.")]
    public static Task<CallToolResult> GetModuleDefinition(SqlServerToolService service, string name, string schema = "dbo",
        string? keyword = null, string[]? keywords = null, int? startLine = null, int? endLine = null,
        int? contextLines = null, int? beforeLines = null, int? afterLines = null, int? maxMatches = null,
        int? occurrence = null, bool collapseOverlaps = true, bool includeLineNumbers = false,
        bool outline = false, bool analyzeTempTables = false, string? database = null, CancellationToken cancellationToken = default)
        => analyzeTempTables
            ? SqlServerMcpTools.AnalyzeModuleTempTables(service, name, schema, database, cancellationToken)
            : SqlServerMcpTools.GetModuleDefinition(service, name, schema, keyword, keywords, startLine, endLine, contextLines,
                beforeLines, afterLines, maxMatches, occurrence, collapseOverlaps, includeLineNumbers, database, cancellationToken, outline);

    [McpServerTool(ReadOnly = true), Description("Use outgoing or both for catalog dependencies of tables and modules. With both, includeTextMatches scans incoming references. Use callers (incoming) for caller analysis, callees for module call sites, or maxDepth for a confirmed graph.")]
    public static Task<CallToolResult> GetDependencies(SqlServerToolService service, string name,
        string schema = "dbo", string direction = "both", int? maxDepth = null, int? limit = null, bool includeTextMatches = false,
        string[]? objectTypes = null, string? database = null, CancellationToken cancellationToken = default)
    {
        var mode = direction?.Trim().ToLowerInvariant();
        if (mode == "incoming") mode = "callers";
        if (mode is not ("outgoing" or "both" or "callers" or "callees"))
            throw V4Config.Invalid("direction must be incoming, outgoing, both, callers or callees.");
        if (maxDepth is not null)
            return SqlServerMcpTools.GetDependencyGraph(service, name, schema, mode == "outgoing" ? "callees" : mode,
                maxDepth.Value, limit, database, cancellationToken);
        return mode switch
        {
            "callers" => SqlServerMcpTools.GetCallers(service, name, schema, objectTypes, limit, database, cancellationToken),
            "callees" => SqlServerMcpTools.GetCallees(service, name, schema, limit, database, cancellationToken),
            _ => service.GetDependenciesAsync(schema, name, mode, cancellationToken, database, includeTextMatches)
        };
    }

    [McpServerTool(ReadOnly = true), Description("Validate script text or a .sql file. targetCheck requires a file and compares against the deployed definition. Static validation alone does not establish deployment readiness.")]
    public static Task<CallToolResult> ValidateTsql(SqlServerToolService service, string? script = null,
        string? filePath = null, bool targetCheck = false, string? sourceName = null, string? detailLevel = null,
        string? diffMode = null, bool includeDiff = false, string? database = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(script) == string.IsNullOrWhiteSpace(filePath) ||
            (targetCheck && string.IsNullOrWhiteSpace(filePath)))
            throw V4Config.Invalid("Provide script or filePath; targetCheck requires filePath.");
        if (targetCheck) return SqlServerMcpTools.ValidateDeployment(service, filePath!, detailLevel, diffMode, includeDiff, database, cancellationToken);
        if (!string.IsNullOrWhiteSpace(filePath)) return SqlServerMcpTools.ValidateTsqlFile(service, filePath, detailLevel, database, cancellationToken);
        return SqlServerMcpTools.ValidateTsqlScript(service, script!, sourceName, detailLevel, database, cancellationToken);
    }

    [McpServerTool(ReadOnly = true), Description("Compare one table/module to a local file or discover a module under root. For a deployment set use verify_deployment_set.")]
    public static Task<CallToolResult> CompareLocalToDb(SqlServerToolService service, string name, string? filePath = null,
        string kind = "module", string schema = "dbo", string? root = null, string[]? patterns = null,
        string[]? excludePatterns = null, int? maxCandidates = null, int? contextLines = null, string? diffMode = null,
        int? maxHunks = null, int? maxDiffLinesPerSide = null, bool includeDetails = false, bool includeDescriptions = false, int? maxTotalTokens = null,
        string[]? fields = null, string? database = null, CancellationToken cancellationToken = default)
        => kind switch
        {
            "table" when filePath != null => SqlServerMcpTools.CompareTableToFile(service, name, filePath,
                schema, includeDetails, includeDescriptions, maxTotalTokens, fields, database, cancellationToken),
            "module" when filePath != null => SqlServerMcpTools.CompareModuleToFile(service, name, filePath,
                schema, contextLines, diffMode, maxHunks, maxDiffLinesPerSide, database, cancellationToken),
            "module" => SqlServerMcpTools.CompareModuleToRepo(service, name, schema, root, patterns, excludePatterns,
                maxCandidates, contextLines, diffMode, maxHunks, maxDiffLinesPerSide, database, cancellationToken),
            _ => throw V4Config.Invalid("Use kind=module or kind=table with filePath.")
        };

    [McpServerTool(ReadOnly = true), Description("Estimate a guarded read-only SELECT without running it. Returns a compact summary unless includeXml is requested.")]
    public static Task<CallToolResult> ExplainQueryPlan(SqlServerToolService service, string? sql = null, bool includeXml = false,
        string? sqlFile = null, int? timeoutSeconds = null, Dictionary<string, object?>? templateValues = null,
        Dictionary<string, object?>? sessionContext = null, string? database = null, CancellationToken cancellationToken = default)
        => includeXml
            ? SqlServerMcpTools.ExplainQueryPlan(service, sql, true, database, cancellationToken, sqlFile, timeoutSeconds, templateValues, sessionContext)
            : SqlServerMcpTools.ExplainQueryPlanSummary(service, sql, database, cancellationToken, sqlFile, timeoutSeconds, templateValues, sessionContext);

    [McpServerTool(ReadOnly = true), Description("Inspect a DEP form/query or DyncUI page using a pageRef from " +
        "trace_lowcode_references, menu:<code/route/name>, dep:form:<number>, dep:query:<number>, or dyncui:<pageName>. " +
        "For bindings_clipped, retry with fields to narrow DyncUI bindings. " +
        "For DEP approval events, check approval.mappings for direct FETCH, INSERT and procedure argument positions. " +
        "Static links do not prove runtime behavior.")]
    public static Task<CallToolResult> InspectLowcodePage(SqlServerToolService service, string pageRef, string? framework = null,
        CancellationToken cancellationToken = default,
        [Description("1-32 exact, case-sensitive DyncUI field names (up to 256 characters each). " +
            "Filters bindings before the limit of 100 per configuration. Check bindingStatus separately for page and controls.")]
        string[]? fields = null) => service.RunBound("inspect_lowcode_page",
            m => m.InspectLowcodePageAsync(pageRef, framework, cancellationToken, fields));

    [McpServerTool(ReadOnly = true), Description("Trace a table, field or procedure to enabled DEP/DyncUI pages. Follow pageRef and check incomplete before concluding no references.")]
    public static Task<CallToolResult> TraceLowcodeReferences(SqlServerToolService service, string keyword, string? framework = null,
        int limit = 20, CancellationToken cancellationToken = default) => service.RunBound("trace_lowcode_references",
            m => m.TraceLowcodeReferencesAsync(keyword, framework, limit, cancellationToken));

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
