using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

public sealed partial class SqlMetadataService
{
    public async Task<object> GetQueryStoreSummaryAsync(
        string schema, string? name, string? since, string? until, int? limit, string? sortBy,
        CancellationToken cancellationToken, bool includeAdhoc = true, string? executionType = null,
        int? snippetLength = null, bool includeWaitStats = false)
    {
        var request = BuildQueryStoreRequest(schema, name, since, until, limit, sortBy, DateTimeOffset.UtcNow,
            includeAdhoc, executionType, snippetLength, includeWaitStats);
        request = request with { Limit = Math.Min(request.Limit, _options.Limits.MaxRows) };
        var state = await GetQueryStoreStateAsync(request.Schema, request.Name, cancellationToken);
        var sql = BuildQueryStoreSummarySql(request.SortBy, state.MajorVersion, request.Name is null,
            request.IncludeAdhoc, request.ExecutionType);
        var waitSql = BuildQueryStoreWaitStatsSql(request, state.MajorVersion);
        var notes = new List<string>();
        if (request.IncludeWaitStats && waitSql is null)
        {
            notes.Add("Query Store wait stats require SQL Server 2017 or later.");
        }
        if (state.ActualState == "OFF")
        {
            return new
            {
                status = "disabled",
                queryStore = state,
                request.Scope,
                request.Schema,
                request.Name,
                items = Array.Empty<object>(),
                waitStats = (object?)null,
                notes,
                hint = "Query Store is disabled; no historical performance conclusion can be drawn. The MCP never enables it."
            };
        }

        var database = _connectionFactory.CurrentDatabase;
        var rows = await QueryStoreQueryAsync(sql,
            [.. QueryStoreWindowParameters(request, state.ObjectId),
             new("@snippetLen", SqlDbType.Int) { Value = request.SnippetLength },
             new("@take", SqlDbType.Int) { Value = request.Limit + 1 }],
            reader => ReadQueryStoreSummaryItem(reader, request, _options.ConnectionName, database), cancellationToken);

        var waitStats = waitSql is not null
            ? await QueryStoreQueryAsync(waitSql,
                [.. QueryStoreWindowParameters(request, state.ObjectId),
                 new("@waitTake", SqlDbType.Int) { Value = Math.Min(15, _options.Limits.MaxRows) }],
                reader => new
                {
                    waitCategory = reader.GetInt32(0),
                    waitCategoryDesc = reader.GetString(1),
                    totalWaitTimeMs = reader.GetInt64(2),
                    avgWaitTimeMs = reader.GetDouble(3),
                    maxWaitTimeMs = reader.GetInt64(4)
                }, cancellationToken)
            : null;

        notes.AddRange([
            "Counts are statement executions, not procedure invocations. Execution types are kept separate.",
            "Averages are weighted by execution count, including multiple active-interval rows. Boundary intervals may include executions outside the requested window.",
            request.Name is null
                ? "Results cover the selected database. An object ID of zero indicates an ad-hoc query."
                : "Only queries attributed to this object_id are included; dynamic SQL and nested modules may have other object IDs. No data does not prove no executions.",
            "Durations and CPU are milliseconds; logical reads and writes are 8-KB pages; memory grants and log usage are MB. Log usage requires SQL Server 2017+.",
            "Read one selected plan with get_query_store_plan; no plan XML is parsed inside SQL Server."
        ]);
        var result = new
        {
            status = rows.Count == 0 ? "no_data" : "available",
            queryStore = state,
            request.Scope,
            request.Schema,
            request.Name,
            window = new { since = request.Since, until = request.Until, semantics = "overlapping_aggregate_intervals" },
            sortBy = request.SortBy,
            items = rows.Take(request.Limit).ToArray(),
            rowCount = Math.Min(rows.Count, request.Limit),
            hasMore = rows.Count > request.Limit,
            limit = request.Limit,
            waitStats,
            notes
        };
        EnsureQueryStoreResultBudget(result);
        return result;
    }

    internal static object ReadQueryStoreSummaryItem(DbDataReader reader, QueryStoreRequest request, string connection, string database)
    {
        var objectId = reader.GetInt64("object_id");
        var objectName = reader.IsDBNull("object_name") ? null : reader.GetString("object_name");
        var schema = reader.IsDBNull("schema_name") ? null : reader.GetString("schema_name");
        var snippet = reader.IsDBNull("query_text_snippet") ? null : TrimIncompleteSurrogate(reader.GetString("query_text_snippet"));
        return new
        {
            queryId = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture),
            planId = reader.GetInt64(1).ToString(CultureInfo.InvariantCulture),
            executionType = reader.GetByte(2),
            executionTypeDescription = reader.GetString(3),
            executionCount = reader.GetInt64(4),
            totalDurationMs = reader.GetDouble(5),
            avgDurationMs = reader.GetDouble(6),
            maxDurationMs = reader.GetDouble(7),
            totalCpuMs = reader.GetDouble(8),
            avgCpuMs = reader.GetDouble(9),
            totalLogicalReadsPages = reader.GetDouble(10),
            avgLogicalReadsPages = reader.GetDouble(11),
            avgMemoryGrantMb = reader.GetDouble(12),
            maxMemoryGrantMb = reader.GetDouble(13),
            firstExecutionTime = reader.GetFieldValue<DateTimeOffset>(14),
            lastExecutionTime = reader.GetFieldValue<DateTimeOffset>(15),
            firstIntervalStart = reader.GetFieldValue<DateTimeOffset>(16),
            lastIntervalEnd = reader.GetFieldValue<DateTimeOffset>(17),
            totalLogicalWritesPages = reader.GetDouble("total_logical_writes_pages"),
            avgLogicalWritesPages = reader.GetDouble("avg_logical_writes_pages"),
            totalLogBytesUsedMb = reader.IsDBNull("total_log_bytes_used_mb") ? (double?)null : reader.GetDouble("total_log_bytes_used_mb"),
            avgLogBytesUsedMb = reader.IsDBNull("avg_log_bytes_used_mb") ? (double?)null : reader.GetDouble("avg_log_bytes_used_mb"),
            objectId,
            objectName,
            isAdhoc = objectId == 0,
            queryTextSnippet = snippet,
            // LEFT can count surrogate pairs as one character. Compare actual UTF-16 byte lengths.
            queryTextTruncated = snippet is not null && reader.GetInt64("query_text_bytes") > 2L * snippet.Length,
            nextRequest = BuildQueryStorePlanRequest(connection, database, reader.GetInt64(1), objectId,
                request.Schema ?? schema, request.Name ?? objectName)
        };
    }

    internal static object BuildQueryStorePlanRequest(string connection, string database, long planId, long objectId, string? schema, string? name)
    {
        var arguments = new Dictionary<string, string>
        {
            ["connection"] = connection,
            ["database"] = database,
            ["planId"] = planId.ToString(CultureInfo.InvariantCulture)
        };
        if (objectId != 0 && schema is not null && name is not null)
        {
            arguments["schema"] = QueryStoreIdentifier(schema);
            arguments["name"] = QueryStoreIdentifier(name);
        }
        return new { tool = "get_query_store_plan", arguments };
    }

    // Delimit literal dots and brackets so the multipart name resolver round-trips them.
    private static string QueryStoreIdentifier(string value)
        => value.IndexOfAny(['.', '[', ']']) >= 0 || value != value.Trim()
            ? $"[{value.Replace("]", "]]", StringComparison.Ordinal)}]" : value;

    public async Task<object> GetQueryStorePlanAsync(
        string schema, string? name, string planId, bool includeXml, CancellationToken cancellationToken)
    {
        name = ValidateQueryStoreObject(schema, name);
        if (!long.TryParse(planId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "planId must be a positive bigint encoded as a decimal string.");
        }

        var state = await GetQueryStoreStateAsync(schema, name, cancellationToken);
        var maxPlanBytes = Math.Min(2 * 1024 * 1024L, _options.Limits.MaxResultMb * 1024L * 1024L);
        var parameters = new List<SqlParameter>
        {
            new("@planId", SqlDbType.BigInt) { Value = id },
            new("@maxPlanBytes", SqlDbType.BigInt) { Value = maxPlanBytes }
        };
        if (state.ObjectId is int objectId)
        {
            parameters.Add(new("@objectId", SqlDbType.Int) { Value = objectId });
        }
        var plans = await QueryStoreQueryAsync(state.ObjectId.HasValue ? QueryStorePlanSql : QueryStorePlanByIdSql,
            parameters.ToArray(),
            reader => new
            {
                queryId = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture),
                isForcedPlan = reader.GetBoolean(1),
                planBytes = reader.IsDBNull(2) ? 0L : reader.GetInt64(2),
                xml = reader.IsDBNull(3) ? null : reader.GetString(3),
                objectId = reader.GetInt64(4),
                objectName = reader.IsDBNull(5) ? null : reader.GetString(5),
                objectSchema = reader.IsDBNull(6) ? null : reader.GetString(6)
            }, cancellationToken);
        var plan = plans.SingleOrDefault();
        if (plan is null)
        {
            throw new SqlMcpException(ErrorCodes.ObjectNotFound,
                name is null ? "Query Store plan was not found in this database." : "Query Store plan was not found for the requested object.",
                hint: "Refresh get_query_store_summary; plans may have been cleaned up. Check the selected database and object.");
        }
        if (plan.planBytes > maxPlanBytes)
        {
            throw new SqlMcpException(ErrorCodes.ResultTooLarge,
                "Query Store plan exceeds the bounded local XML analysis limit.",
                $"Plan bytes: {plan.planBytes}; limit: {maxPlanBytes}. No partial XML was parsed.");
        }
        var summary = plan.xml is null ? null : SummarizeShowplanXml([plan.xml]);
        var result = new
        {
            status = summary is null ? "unavailable" : summary.ParseErrors.Length > 0 ? "invalid_plan" : "available",
            schema = name is null ? plan.objectSchema : schema,
            name,
            plan.objectId,
            plan.objectName,
            planId = id.ToString(CultureInfo.InvariantCulture),
            plan.queryId,
            plan.isForcedPlan,
            plan.planBytes,
            queryStore = state,
            summary,
            xml = includeXml ? plan.xml : null,
            note = "Stored compiled plan, parsed locally. The target statement was not executed; this is not an actual runtime execution plan."
        };
        EnsureQueryStoreResultBudget(result);
        return result;
    }

    private async Task<QueryStoreState> GetQueryStoreStateAsync(string? schema, string? name, CancellationToken cancellationToken)
    {
        // Resolve the object in the current database only. No USE, cross-database names or server DMV access.
        var identitySql = name is null
            ? "SELECT major_version=CONVERT(INT, SERVERPROPERTY('ProductMajorVersion')), object_id=CAST(NULL AS INT);"
            : """
            SELECT major_version=CONVERT(INT, SERVERPROPERTY('ProductMajorVersion')),
                object_id=(SELECT O.object_id FROM sys.objects O JOIN sys.schemas S ON S.schema_id=O.schema_id
                           WHERE S.name=@schema AND O.name=@name);
            """;
        var identities = await QueryStoreQueryAsync(identitySql,
            name is null ? [] : [new("@schema", SqlDbType.NVarChar, 128) { Value = schema },
             new("@name", SqlDbType.NVarChar, 128) { Value = name }],
            reader => (MajorVersion: reader.IsDBNull(0) ? 0 : reader.GetInt32(0),
                ObjectId: reader.IsDBNull(1) ? (int?)null : reader.GetInt32(1)), cancellationToken);
        var identity = identities.Single();
        if (identity.MajorVersion < 13)
        {
            throw new SqlMcpException(ErrorCodes.QueryStoreUnavailable, "Query Store requires SQL Server 2016 or later.");
        }
        if (name is not null && identity.ObjectId is null)
        {
            throw new SqlMcpException(ErrorCodes.ObjectNotFound,
                "The requested Query Store object is missing or not visible in the current database.",
                hint: "Use find_objects with resolve set to the object name and schema set to the expected schema. Check metadata visibility on the same connection and database.");
        }
        var states = await QueryStoreQueryAsync(
            "SELECT actual_state_desc, desired_state_desc, readonly_reason, interval_length_minutes FROM sys.database_query_store_options;",
            [], reader => new QueryStoreState(identity.MajorVersion, identity.ObjectId, reader.GetString(0), reader.GetString(1),
                reader.GetInt32(2), reader.GetInt64(3)), cancellationToken);
        return states.SingleOrDefault() ?? throw new SqlMcpException(ErrorCodes.QueryStoreUnavailable, "Query Store options were unavailable.");
    }

    private async Task<List<T>> QueryStoreQueryAsync<T>(string sql, SqlParameter[] parameters,
        Func<SqlDataReader, T> map, CancellationToken cancellationToken)
    {
        _sqlGuard.ValidateReadonlyQuery(sql, _connectionFactory.CurrentDatabase);
        try
        {
            return await QueryAsync($"SET LOCK_TIMEOUT {_options.Limits.LockTimeoutMs};\n{sql}", parameters, map, cancellationToken);
        }
        catch (SqlMcpException ex) when (ex.SqlErrorNumber is 229 or 297 or 300)
        {
            throw new SqlMcpException(ErrorCodes.QueryStorePermissionRequired,
                "SQL Server denied access to database Query Store metadata.", ex.Detail,
                "Ask an authorized administrator to check VIEW DATABASE STATE (SQL Server 2016-2019) or VIEW DATABASE PERFORMANCE STATE (SQL Server 2022+). The MCP does not grant permissions.",
                ex, ex.SqlErrorNumber, ex.LineNumber);
        }
        catch (SqlMcpException ex) when (ex.ErrorCode == ErrorCodes.SqlTimeout)
        {
            throw new SqlMcpException(ex.ErrorCode, ex.Message, ex.Detail,
                "Narrow the Query Store time window and inspect one object/plan at a time. A timeout is inconclusive, not evidence of no executions. The configured timeout was not increased.",
                ex, ex.SqlErrorNumber, ex.LineNumber);
        }
    }

    private void EnsureQueryStoreResultBudget(object result)
    {
        if (JsonResponse.GetSuccessPayloadLengthBytes(result, _options, _connectionFactory.CachedUserName, database: _connectionFactory.CurrentDatabase) + 256
            > _options.Limits.MaxResultMb * 1024L * 1024L)
        {
            throw new SqlMcpException(ErrorCodes.ResultTooLarge, "Query Store response exceeded maxResultMb.",
                hint: "Lower limit or omit raw XML.");
        }
    }

    private static string? ValidateQueryStoreObject(string schema, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }
        ValidateMetadataIdentifier(schema, nameof(schema));
        ValidateMetadataIdentifier(name, nameof(name));
        return name;
    }

    internal static QueryStoreRequest BuildQueryStoreRequest(string schema, string? name, string? since, string? until,
        int? limit, string? sortBy, DateTimeOffset now, bool includeAdhoc = true, string? executionType = null,
        int? snippetLength = null, bool includeWaitStats = false)
    {
        name = ValidateQueryStoreObject(schema, name);
        byte? type = executionType?.ToLowerInvariant() switch
        {
            null or "all" => null,
            "regular" => 0,
            "aborted" => 3,
            "exception" => 4,
            _ => throw new SqlMcpException(ErrorCodes.ConfigInvalid, "executionType must be all, regular, aborted, or exception.")
        };
        var end = (until is null ? now : ParseQueryStoreTime(until)).ToUniversalTime();
        if (since is null && end.UtcDateTime < DateTime.MinValue.AddDays(1))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "until is too early for the default 24-hour window.");
        }
        var start = since is null ? end.AddHours(-24) : ParseQueryStoreTime(since);
        if (start >= end || end - start > TimeSpan.FromDays(31))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Query Store requires since < until and a window of at most 31 days.");
        }
        if (limit is < 1 or > 50)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Query Store limit must be between 1 and 50.");
        }
        var sort = (sortBy ?? "total_duration").ToLowerInvariant();
        _ = QueryStoreSortColumn(sort);
        return new(name is null ? null : schema, name, start.ToUniversalTime(), end.ToUniversalTime(), limit ?? 10, sort,
            includeAdhoc, type, Math.Clamp(snippetLength ?? 240, 80, 1024), includeWaitStats);
    }

    private static DateTimeOffset ParseQueryStoreTime(string value)
    {
        if (!Regex.IsMatch(value, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant)
            || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Query Store timestamps must be ISO 8601 with an explicit Z or UTC offset.");
        }
        return parsed;
    }

    private static void ValidateMetadataIdentifier(string value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Contains('\0'))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, $"{parameter} must be one non-empty SQL identifier of at most 128 characters; supply schema and name separately.");
        }
    }

    private static string TrimIncompleteSurrogate(string text)
        => text.Length > 0 && char.IsHighSurrogate(text[^1]) ? text[..^1] : text;

    private static string QueryStoreSortColumn(string sortBy) => sortBy switch
    {
        "total_duration" => "total_duration_ms",
        "avg_duration" => "avg_duration_ms",
        "max_duration" => "max_duration_ms",
        "logical_writes" => "total_logical_writes_pages",
        "log_bytes_used" => "total_log_bytes_used_mb",
        "cpu" => "total_cpu_ms",
        "logical_reads" => "total_logical_reads_pages",
        "memory" => "max_memory_grant_mb",
        "executions" => "execution_count",
        _ => throw new SqlMcpException(ErrorCodes.ConfigInvalid,
            "sortBy must be total_duration, avg_duration, max_duration, cpu, logical_reads, logical_writes, log_bytes_used, memory, or executions.")
    };

    private static IEnumerable<SqlParameter> QueryStoreWindowParameters(QueryStoreRequest request, int? objectId)
    {
        yield return new("@since", SqlDbType.DateTimeOffset) { Value = request.Since };
        yield return new("@until", SqlDbType.DateTimeOffset) { Value = request.Until };
        if (objectId.HasValue)
        {
            yield return new("@objectId", SqlDbType.Int) { Value = objectId.Value };
        }
        if (request.ExecutionType.HasValue)
        {
            yield return new("@executionType", SqlDbType.TinyInt) { Value = request.ExecutionType.Value };
        }
    }

    private const string QueryStoreIntervals = """
        WITH intervals AS (
            SELECT runtime_stats_interval_id, start_time, end_time
            FROM sys.query_store_runtime_stats_interval
            WHERE start_time < @until AND end_time > @since
        )
        """;

    private static string QueryStoreObjectFilter(bool databaseWide, bool includeAdhoc)
        => !databaseWide ? "AND Q.object_id = @objectId" : includeAdhoc ? "" : "AND Q.object_id <> 0";

    internal static string BuildQueryStoreSummarySql(string sortBy, int majorVersion = 14, bool databaseWide = false,
        bool includeAdhoc = true, byte? executionType = null)
    {
        var sortColumn = QueryStoreSortColumn(sortBy);
        if (majorVersion < 14 && sortBy == "log_bytes_used")
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Sorting by log_bytes_used requires SQL Server 2017 or later.");
        }
        // SQL Server 2016 binds column names even inside an unreachable CASE branch.
        var logMetrics = majorVersion >= 14
            ? """
              total_log_bytes_used_mb=SUM(R.avg_log_bytes_used*R.count_executions)/1048576.0,
              avg_log_bytes_used_mb=SUM(R.avg_log_bytes_used*R.count_executions)/NULLIF(SUM(R.count_executions),0)/1048576.0
              """
            : "total_log_bytes_used_mb=CAST(NULL AS FLOAT), avg_log_bytes_used_mb=CAST(NULL AS FLOAT)";
        return $$"""
            {{QueryStoreIntervals}}, aggregated AS (
                SELECT Q.query_id, P.plan_id, R.execution_type,
                    execution_type_desc=MAX(R.execution_type_desc),
                    execution_count=SUM(R.count_executions),
                    total_duration_ms=SUM(R.avg_duration*R.count_executions)/1000.0,
                    avg_duration_ms=SUM(R.avg_duration*R.count_executions)/NULLIF(SUM(R.count_executions),0)/1000.0,
                    max_duration_ms=CONVERT(FLOAT,MAX(R.max_duration))/1000.0,
                    total_cpu_ms=SUM(R.avg_cpu_time*R.count_executions)/1000.0,
                    avg_cpu_ms=SUM(R.avg_cpu_time*R.count_executions)/NULLIF(SUM(R.count_executions),0)/1000.0,
                    total_logical_reads_pages=SUM(R.avg_logical_io_reads*R.count_executions),
                    avg_logical_reads_pages=SUM(R.avg_logical_io_reads*R.count_executions)/NULLIF(SUM(R.count_executions),0),
                    avg_memory_grant_mb=SUM(R.avg_query_max_used_memory*R.count_executions)/NULLIF(SUM(R.count_executions),0)/128.0,
                    max_memory_grant_mb=CONVERT(FLOAT,MAX(R.max_query_max_used_memory))/128.0,
                    first_execution_time=MIN(R.first_execution_time), last_execution_time=MAX(R.last_execution_time),
                    first_interval_start=MIN(I.start_time), last_interval_end=MAX(I.end_time),
                    total_logical_writes_pages=SUM(R.avg_logical_io_writes*R.count_executions),
                    avg_logical_writes_pages=SUM(R.avg_logical_io_writes*R.count_executions)/NULLIF(SUM(R.count_executions),0),
                    {{logMetrics}}
                FROM intervals I
                JOIN sys.query_store_runtime_stats R ON R.runtime_stats_interval_id = I.runtime_stats_interval_id
                JOIN sys.query_store_plan P ON P.plan_id=R.plan_id
                JOIN sys.query_store_query Q ON Q.query_id=P.query_id
                WHERE R.first_execution_time<@until AND R.last_execution_time>=@since AND R.count_executions>0
                    {{QueryStoreObjectFilter(databaseWide, includeAdhoc)}}
                    {{(executionType.HasValue ? "AND R.execution_type = @executionType" : "")}}
                GROUP BY Q.query_id, P.plan_id, R.execution_type
            ), selected AS (
                SELECT TOP (@take) * FROM aggregated
                ORDER BY {{sortColumn}} DESC, query_id, plan_id, execution_type
            )
            SELECT A.*, object_id=CONVERT(BIGINT,Q.object_id), object_name=OBJECT_NAME(Q.object_id), schema_name=OBJECT_SCHEMA_NAME(Q.object_id),
                query_text_snippet=LEFT(T.query_sql_text, @snippetLen), query_text_bytes=DATALENGTH(T.query_sql_text)
            FROM selected A
            JOIN sys.query_store_query Q ON Q.query_id=A.query_id
            LEFT JOIN sys.query_store_query_text T ON T.query_text_id=Q.query_text_id
            ORDER BY A.{{sortColumn}} DESC, A.query_id, A.plan_id, A.execution_type;
            """;
    }

    internal static string? BuildQueryStoreWaitStatsSql(QueryStoreRequest request, int majorVersion)
    {
        if (!request.IncludeWaitStats || majorVersion < 14)
        {
            return null;
        }

        // Both views can contain multiple rows for an active interval. Aggregate each side before
        // joining to avoid multiplying waits or execution counts when computing per-execution waits.
        return $$"""
            {{QueryStoreIntervals}}, waits AS (
                SELECT W.plan_id, W.runtime_stats_interval_id, W.execution_type, W.wait_category,
                    wait_category_desc=MAX(W.wait_category_desc),
                    total_ms=SUM(W.total_query_wait_time_ms), max_ms=MAX(W.max_query_wait_time_ms)
                FROM intervals I
                JOIN sys.query_store_wait_stats W ON W.runtime_stats_interval_id = I.runtime_stats_interval_id
                JOIN sys.query_store_plan P ON P.plan_id=W.plan_id
                JOIN sys.query_store_query Q ON Q.query_id=P.query_id
                WHERE W.total_query_wait_time_ms > 0
                    {{QueryStoreObjectFilter(request.Name is null, request.IncludeAdhoc)}}
                    {{(request.ExecutionType.HasValue ? "AND W.execution_type = @executionType" : "")}}
                GROUP BY W.plan_id, W.runtime_stats_interval_id, W.execution_type, W.wait_category
            ), executions AS (
                SELECT R.plan_id, R.runtime_stats_interval_id, R.execution_type, execution_count=SUM(R.count_executions)
                FROM intervals I
                JOIN sys.query_store_runtime_stats R ON R.runtime_stats_interval_id = I.runtime_stats_interval_id
                WHERE R.count_executions > 0
                    {{(request.ExecutionType.HasValue ? "AND R.execution_type = @executionType" : "")}}
                GROUP BY R.plan_id, R.runtime_stats_interval_id, R.execution_type
            )
            SELECT TOP (@waitTake) wait_category=CONVERT(INT,W.wait_category), wait_category_desc=MAX(W.wait_category_desc),
                total_wait_time_ms=SUM(W.total_ms),
                avg_wait_time_ms=CONVERT(FLOAT,SUM(W.total_ms))/SUM(E.execution_count),
                max_wait_time_ms=MAX(W.max_ms)
            FROM waits W
            JOIN executions E ON E.plan_id=W.plan_id AND E.runtime_stats_interval_id=W.runtime_stats_interval_id
                AND E.execution_type=W.execution_type
            GROUP BY W.wait_category
            ORDER BY total_wait_time_ms DESC, W.wait_category;
            """;
    }

    private const string QueryStorePlanSelect = """
        SELECT Q.query_id, P.is_forced_plan, plan_bytes=DATALENGTH(P.query_plan),
            plan_xml=CASE WHEN DATALENGTH(P.query_plan)<=@maxPlanBytes THEN P.query_plan ELSE NULL END,
            object_id=CONVERT(BIGINT,Q.object_id), object_name=OBJECT_NAME(Q.object_id), schema_name=OBJECT_SCHEMA_NAME(Q.object_id)
        FROM sys.query_store_plan P JOIN sys.query_store_query Q ON Q.query_id=P.query_id
        WHERE P.plan_id = @planId
        """;

    internal const string QueryStorePlanSql = QueryStorePlanSelect + " AND Q.object_id = @objectId;";
    internal const string QueryStorePlanByIdSql = QueryStorePlanSelect + ";";

    internal sealed record QueryStoreRequest(string? Schema, string? Name, DateTimeOffset Since, DateTimeOffset Until,
        int Limit, string SortBy, bool IncludeAdhoc, byte? ExecutionType, int SnippetLength, bool IncludeWaitStats)
    {
        public string Scope => Name is null ? "database" : "object";
    }

    private sealed record QueryStoreState(int MajorVersion, int? ObjectId, string ActualState, string DesiredState, int ReadonlyReason, long IntervalLengthMinutes);
}
