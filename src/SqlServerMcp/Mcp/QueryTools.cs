using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SqlServerMcp.Core;
using SqlServerMcp.Configuration;
using SqlServerMcp.Features;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Mcp;

internal static class QueryTools
{
    internal const string TimeoutHelp = "Optional SQL command timeout in seconds. For known slow reads, set it up front. See list_connections.limits for the current default and maximum (normally 60 and 300). Minimum 1.";
    private const string SqlFileGuidance = "Prefer sqlFile (write to a local .sql file and iterate via small edits) for SQL over ~60 lines / 3 KB or any SQL run more than once; use inline sql only for short one-off queries.";
    private const string TemplateHelp = "Raw SQL fragments for numeric (0 or {0}) or case-sensitive named keys (include the colon, e.g. :PageIndex). Named keys skip literals, quoted identifiers and comments. Final SQL is guarded. Use parameters for data where supported.";
    private const string SessionHelp = "Set SESSION_CONTEXT for this call only, e.g. { \"curr.company.pt_id\": 1 }. Up to 20 keys (1-128 chars). Values: null, string (up to 4000 chars), number or boolean.";

    private static (string Schema, string? Name) ResolveScope(SqlServerMcpOptions options, string schema, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return (schema, null);
        var (_, resolvedSchema, resolvedName) = options.ResolveQualifiedObject(options.Database, schema, name);
        if (string.IsNullOrWhiteSpace(resolvedName))
            throw V4Config.Invalid("A qualified Query Store object name cannot be empty.");
        return (resolvedSchema, resolvedName);
    }

    internal static readonly ToolDefinition[] Definitions =
    [
        new(ToolPolicy.For("get_query_store_summary"), GetQueryStoreSummary),
        new(ToolPolicy.For("get_query_store_plan"), GetQueryStorePlan),
        new(ToolPolicy.For("run_readonly_query"), RunReadonlyQuery),
        new(ToolPolicy.For("run_readonly_batch"), RunReadonlyBatch),
        new(ToolPolicy.For("describe_query_result"), DescribeQueryResult),
        new(ToolPolicy.For("explain_query_plan"), ExplainQueryPlan),
        new(ToolPolicy.For("read_lob"), ReadLob),
    ];

    [McpServerTool(ReadOnly = true), Description("Rank Query Store statement/plan groups across a database or for one object. Includes ad-hoc queries by default. Returns execution-weighted metrics by execution type without loading plan XML. No data does not prove no executions.")]
    internal static Task<CallToolResult> GetQueryStoreSummary(
        RequestContext<CallToolRequestParams> context,
        [Description("Optional object, schema.object or database.schema.object. Omit for database-wide Top-N.")] string? name = null,
        [Description("Object schema when name is supplied.")] string schema = "dbo",
        [Description("Window start, ISO 8601 with Z or UTC offset. Defaults to 24 hours before until.")] string? since = null,
        [Description("Window end, ISO 8601 with Z or UTC offset. Defaults to now. Window must be <=31 days; boundary intervals may include executions outside it.")] string? until = null,
        [Description("Number of statement/plan/execution-type groups, 1..50; default 10.")] int? limit = null,
        [Description("total_duration (default), avg_duration, max_duration, cpu, logical_reads, logical_writes, log_bytes_used (SQL Server 2017+), memory, or executions.")] string? sortBy = null,
        CancellationToken cancellationToken = default,
        [Description("Include ad-hoc queries (object_id = 0) in database-wide results.")] bool includeAdhoc = true,
        [Description("all (default), regular, aborted, or exception.")] string? executionType = null,
        [Description("Query text snippet length, default 240, clamped to 80..1024.")] int? snippetLength = null,
        [Description("Also return the top 15 wait categories for the selected scope and window (SQL Server 2017+).")] bool includeWaitStats = false)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("get_query_store_summary"));
        return call.RunAsync(() =>
        {
            var target = call.Target;
            var resolved = ResolveScope(target.Options, schema, name);
            return target.Metadata.QueryStore.GetQueryStoreSummaryAsync(resolved.Schema, resolved.Name, since, until, limit, sortBy,
                cancellationToken, includeAdhoc, executionType, snippetLength, includeWaitStats);
        }, schema, name);
    }

    [McpServerTool(ReadOnly = true), Description("Read one bounded Query Store plan by planId in the selected database. Optionally verify object ownership. Summarizes compiled plan XML locally without executing the statement.")]
    internal static Task<CallToolResult> GetQueryStorePlan(
        RequestContext<CallToolRequestParams> context,
        [Description("Positive Query Store plan_id as a decimal string, preserving bigint precision.")] string planId,
        [Description("Optional object, schema.object or database.schema.object for ownership verification. Omit for ad-hoc plans.")] string? name = null,
        [Description("Object schema when name is supplied.")] string schema = "dbo",
        [Description("Include complete raw XML; default false. Plans over the byte limit are rejected without partial parsing.")] bool includeXml = false,
        CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("get_query_store_plan"));
        return call.RunAsync(() =>
        {
            var target = call.Target;
            var resolved = ResolveScope(target.Options, schema, name);
            return target.Metadata.QueryStore.GetQueryStorePlanAsync(resolved.Schema, resolved.Name, planId, includeXml, cancellationToken);
        }, schema, name);
    }

    [McpServerTool(ReadOnly = true), Description("Read rows or compute exact totals with one guarded SELECT or CTE. Combine related facts when safe. Aggregate before joining different grains to avoid duplicate counts. rowFormat: objects (default) or compact (arrays). For shape only use describe_query_result. " + SqlFileGuidance)]
    internal static Task<CallToolResult> RunReadonlyQuery(
        RequestContext<CallToolRequestParams> context,
        [Description("Single read-only SELECT or WITH CTE query.")] string? sql = null,
        [Description("Optional named SQL parameters, for example { \"id\": 123, \"name\": \"abc\" }. Use @id and @name in SQL.")] Dictionary<string, object?>? parameters = null,
        [Description("Maximum rows to return; capped by server config.")] int? maxRows = null,
        [Description("Opaque pagination cursor returned by a previous run_readonly_query call. The query should have deterministic ORDER BY for stable pages.")] string? cursor = null,
        CancellationToken cancellationToken = default,
        [Description("Absolute local SQL file path (up to 4 MiB). Supply exactly one of sql or sqlFile.")] string? sqlFile = null,
        [Description(TimeoutHelp)] int? timeoutSeconds = null,
        [Description("Include SQL type, nullability, length, precision and scale in columns.")] bool includeColumnTypes = false,
        [Description("objects (default) uses column keys. compact returns arrays in column ordinal order.")] string? rowFormat = null,
        [Description(TemplateHelp)] Dictionary<string, object?>? templateValues = null,
        [Description(SessionHelp)] Dictionary<string, object?>? sessionContext = null)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("run_readonly_query"));
        var input = new SqlMetadataService.SqlInput(sql, sqlFile);
        return call.RunAsync(() => call.Target.Metadata.Queries.RunReadonlyQueryCoreAsync(input,
            parameters, maxRows, cursor, cancellationToken, timeoutSeconds, includeColumnTypes, rowFormat,
            templateValues, sessionContext), sql: sql, resolvedSql: () => input.Text);
    }

    [McpServerTool(ReadOnly = true), Description("Run a guarded diagnostic batch with IF/BEGIN..END, safe SET options, local variables, local #temp writes, TRUNCATE TABLE #temp and DROP TABLE #temp, and SELECT result sets. Permanent writes, EXEC and explicit transactions are rejected. The transaction is always rolled back. " + SqlFileGuidance)]
    internal static Task<CallToolResult> RunReadonlyBatch(
        RequestContext<CallToolRequestParams> context,
        [Description("Guarded diagnostic batch with at least one SELECT result set. Business-table writes, EXEC, dynamic SQL, DDL beyond local #temp creation, indexing and cleanup, explicit transactions, sequence advancement, and cross-database violations are rejected.")] string? sql = null,
        [Description("Optional named SQL parameters.")] Dictionary<string, object?>? parameters = null,
        [Description("Maximum rows from each result set.")] int? maxRows = null,
        CancellationToken cancellationToken = default,
        [Description("Absolute local SQL file path (up to 4 MiB). Supply exactly one of sql or sqlFile.")] string? sqlFile = null,
        [Description(TimeoutHelp)] int? timeoutSeconds = null,
        [Description("Include SQL type, nullability, length, precision and scale in columns.")] bool includeColumnTypes = false,
        [Description("objects (default) uses column keys. compact returns arrays in column ordinal order.")] string? rowFormat = null,
        [Description(TemplateHelp)] Dictionary<string, object?>? templateValues = null,
        [Description(SessionHelp)] Dictionary<string, object?>? sessionContext = null)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("run_readonly_batch"));
        var input = new SqlMetadataService.SqlInput(sql, sqlFile);
        return call.RunAsync(() => call.Target.Metadata.Queries.RunReadonlyBatchCoreAsync(input,
            parameters, maxRows, cancellationToken, timeoutSeconds, includeColumnTypes, rowFormat,
            templateValues, sessionContext), sql: sql, resolvedSql: () => input.Text);
    }

    [McpServerTool(ReadOnly = true), Description("Describe the result columns for one guarded read-only SELECT or WITH CTE query without executing it, optionally applying explicit UI SQL template replacements first. " + SqlFileGuidance)]
    internal static Task<CallToolResult> DescribeQueryResult(
        RequestContext<CallToolRequestParams> context,
        [Description("Single read-only SELECT or WITH CTE query to describe.")] string? sql = null,
        [Description("Optional named SQL parameters used to infer parameter definitions.")] Dictionary<string, object?>? parameters = null,
        [Description(TemplateHelp)] Dictionary<string, object?>? templateValues = null,
        CancellationToken cancellationToken = default,
        [Description("Absolute local SQL file path (up to 4 MiB). Supply exactly one of sql or sqlFile.")] string? sqlFile = null,
        [Description(SessionHelp)] Dictionary<string, object?>? sessionContext = null)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("describe_query_result"));
        var input = new SqlMetadataService.SqlInput(sql, sqlFile);
        return call.RunAsync(() => call.Target.Metadata.Queries.DescribeQueryResultCoreAsync(input,
            parameters, templateValues, cancellationToken, sessionContext), sql: sql, resolvedSql: () => input.Text);
    }

    [McpServerTool(ReadOnly = true), Description("Estimate a guarded read-only SELECT without running it. Returns a compact summary unless includeXml is requested.")]
    internal static Task<CallToolResult> ExplainQueryPlan(RequestContext<CallToolRequestParams> context, string? sql = null, bool includeXml = false,
        string? sqlFile = null, [Description(TimeoutHelp)] int? timeoutSeconds = null,
        Dictionary<string, object?>? templateValues = null,
        Dictionary<string, object?>? sessionContext = null, CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("explain_query_plan"));
        var input = new SqlMetadataService.SqlInput(sql, sqlFile);
        return call.RunAsync(() => call.Target.Metadata.Queries.ExplainQueryPlanCoreAsync(input,
            includeXml, cancellationToken, timeoutSeconds, templateValues, sessionContext), sql: sql, resolvedSql: () => input.Text);
    }

    [McpServerTool(ReadOnly = true), Description("Read exactly one text or binary LOB selected by one guarded read-only query. Hashes the complete value and returns a bounded resumable chunk without MaxTextLength truncation; check hasMore=false (nextCursor=null) for end-of-LOB (partial=true only indicates the returned chunk is a subset of the full value, including the final chunk when offset > 0). Optional offset jumps directly to a 0-based position; optional searchTerms scan the complete text value; optional ReportString inspection validates Base64/GZip/UTF-8/XML bytes.")]
    internal static Task<CallToolResult> ReadLob(
        RequestContext<CallToolRequestParams> context,
        [Description("Single guarded SELECT that must return exactly one row and one LOB column.")] string sql,
        [Description("Optional named SQL parameters for the unique key predicate.")] Dictionary<string, object?>? parameters = null,
        [Description("Chunk size in characters for text or bytes for binary; capped by limits.maxLobChunkSize.")] int? chunkSize = null,
        [Description("Opaque cursor from the prior read_lob call. It binds SQL, parameters, kind, lengths, and an exact source identity (UTF-16LE code units for text, raw bytes for binary); source changes require restarting from the first chunk.")] string? cursor = null,
        [Description("Optional 0-based start offset (UTF-16 characters for text LOBs, bytes for binary LOBs) for random-access slicing, e.g. jumping directly to CHARINDEX or searchTerms match positions. Mutually exclusive with cursor.")] long? offset = null,
        [Description("When true, treat the text value as Base64 + GZip + UTF-8 XML and return byte-preserving container metadata.")] bool inspectBase64GzipXml = false,
        [Description("Optional XML element local name that must occur exactly once.")] string? targetElementName = null,
        [Description("Optional attribute local name used with targetElementName.")] string? targetAttributeName = null,
        [Description("Optional exact attribute value used with targetAttributeName.")] string? targetAttributeValue = null,
        [Description("Optional literal terms to search across the complete text LOB using ordinal case-insensitive matching. Up to 10 distinct terms of at most 512 UTF-16 code units; whitespace is literal, null/empty entries ignored, counts non-overlapping per term. Unsupported for non-null binary LOBs; null values have no search result. Repeat on cursor calls to search the whole current value.")] string[]? searchTerms = null,
        [Description("UTF-16 context units before/after each match, default 160, clamped to 0..500. Original unredacted snippets have zero-based, end-exclusive offsets and a shared response byte budget.")] int? searchContextCharacters = null,
        [Description("Maximum returned matches per search term. Defaults to 10, clamped to 1..20; byte budget may return fewer contexts, with exact total counts and search.truncated=true.")] int? maxMatchesPerTerm = null,
        CancellationToken cancellationToken = default)
    {
        var call = ToolInvocation.Get(context, ToolPolicy.For("read_lob"));
        return call.RunAsync(() => call.Target.Metadata.Queries.ReadLobAsync(sql, parameters,
            chunkSize, cursor, inspectBase64GzipXml, targetElementName, targetAttributeName, targetAttributeValue,
            searchTerms, searchContextCharacters, maxMatchesPerTerm, cancellationToken, offset), sql: sql);
    }
}
