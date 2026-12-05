using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

public sealed partial class SqlMetadataService
{
    public async Task<object> GetQueryStoreSummaryAsync(
        string schema, string name, string? since, string? until, int? limit, string? sortBy,
        CancellationToken cancellationToken)
    {
        var request = BuildQueryStoreRequest(schema, name, since, until, limit, sortBy, DateTimeOffset.UtcNow);
        request = request with { Limit = Math.Min(request.Limit, _options.Limits.MaxRows) };
        var state = await GetQueryStoreStateAsync(request.Schema, request.Name, cancellationToken);
        if (state.ActualState == "OFF")
        {
            return new
            {
                status = "disabled",
                queryStore = state,
                items = Array.Empty<object>(),
                hint = "Query Store is disabled; no historical performance conclusion can be drawn. The MCP never enables it."
            };
        }

        var rows = await QueryStoreQueryAsync(BuildQueryStoreSummarySql(request.SortBy),
            [new("@objectId", SqlDbType.Int) { Value = state.ObjectId },
             new("@since", SqlDbType.DateTimeOffset) { Value = request.Since },
             new("@until", SqlDbType.DateTimeOffset) { Value = request.Until },
             new("@take", SqlDbType.Int) { Value = request.Limit + 1 }],
            reader => new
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
                firstExecutionTime = reader.GetDateTimeOffset(14),
                lastExecutionTime = reader.GetDateTimeOffset(15),
                firstIntervalStart = reader.GetDateTimeOffset(16),
                lastIntervalEnd = reader.GetDateTimeOffset(17),
                queryTextSnippet = reader.IsDBNull(18) ? null : TrimIncompleteSurrogate(reader.GetString(18)),
                queryTextTruncated = !reader.IsDBNull(19) && reader.GetInt64(19) > 1024,
                nextRequest = new
                {
                    tool = "get_query_store_plan",
                    arguments = new
                    {
                        schema = request.Schema,
                        name = request.Name,
                        planId = reader.GetInt64(1).ToString(CultureInfo.InvariantCulture)
                    }
                }
            }, cancellationToken);

        var result = new
        {
            status = rows.Count == 0 ? "no_data" : "available",
            queryStore = state,
            schema = request.Schema,
            name = request.Name,
            window = new { since = request.Since, until = request.Until, semantics = "overlapping_aggregate_intervals" },
            sortBy = request.SortBy,
            items = rows.Take(request.Limit).ToArray(),
            rowCount = Math.Min(rows.Count, request.Limit),
            hasMore = rows.Count > request.Limit,
            limit = request.Limit,
            notes = new[]
            {
                "Counts are statement executions, not procedure invocations. Execution types are kept separate.",
                "Averages are weighted by execution count, including multiple active-interval rows. Boundary intervals may include executions outside the requested window.",
                "Only queries attributed to this object_id are included; dynamic SQL and nested modules may have other object IDs. No data does not prove no executions.",
                "Durations and CPU are milliseconds; logical reads are 8-KB pages; memory grants are MB. These are Query Store aggregates, not live requests or blocking evidence.",
                "Read one selected plan with get_query_store_plan; no plan XML is parsed inside SQL Server."
            }
        };
        EnsureQueryStoreResultBudget(result);
        return result;
    }

    public async Task<object> GetQueryStorePlanAsync(
        string schema, string name, string planId, bool includeXml, CancellationToken cancellationToken)
    {
        ValidateMetadataIdentifier(schema, nameof(schema));
        ValidateMetadataIdentifier(name, nameof(name));
        if (!long.TryParse(planId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "planId must be a positive bigint encoded as a decimal string.");
        }

        var state = await GetQueryStoreStateAsync(schema, name, cancellationToken);
        var maxPlanBytes = Math.Min(2 * 1024 * 1024L, _options.Limits.MaxResultMb * 1024L * 1024L);
        var plans = await QueryStoreQueryAsync(QueryStorePlanSql,
            [new("@planId", SqlDbType.BigInt) { Value = id },
             new("@objectId", SqlDbType.Int) { Value = state.ObjectId },
             new("@maxPlanBytes", SqlDbType.BigInt) { Value = maxPlanBytes }],
            reader => new
            {
                queryId = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture),
                isForcedPlan = reader.GetBoolean(1),
                planBytes = reader.IsDBNull(2) ? 0L : reader.GetInt64(2),
                xml = reader.IsDBNull(3) ? null : reader.GetString(3)
            }, cancellationToken);
        var plan = plans.SingleOrDefault();
        if (plan is null)
        {
            throw new SqlMcpException(ErrorCodes.ObjectNotFound,
                "Query Store plan was not found for the requested object.",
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
            schema,
            name,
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

    private async Task<QueryStoreState> GetQueryStoreStateAsync(string schema, string name, CancellationToken cancellationToken)
    {
        // Resolve the object in the current database only. No USE, cross-database names or server DMV access.
        const string identitySql = """
            SELECT major_version=CONVERT(INT, SERVERPROPERTY('ProductMajorVersion')),
                object_id=(SELECT O.object_id FROM sys.objects O JOIN sys.schemas S ON S.schema_id=O.schema_id
                           WHERE S.name=@schema AND O.name=@name);
            """;
        var identities = await QueryStoreQueryAsync(identitySql,
            [new("@schema", SqlDbType.NVarChar, 128) { Value = schema },
             new("@name", SqlDbType.NVarChar, 128) { Value = name }],
            reader => (MajorVersion: reader.IsDBNull(0) ? 0 : reader.GetInt32(0),
                ObjectId: reader.IsDBNull(1) ? (int?)null : reader.GetInt32(1)), cancellationToken);
        var identity = identities.Single();
        if (identity.MajorVersion < 13)
        {
            throw new SqlMcpException(ErrorCodes.QueryStoreUnavailable, "Query Store requires SQL Server 2016 or later.");
        }
        if (identity.ObjectId is null)
        {
            throw new SqlMcpException(ErrorCodes.ObjectNotFound,
                "The requested Query Store object is missing or not visible in the current database.",
                hint: "Use resolve_object or find_objects to confirm the schema/name and metadata visibility.");
        }
        var states = await QueryStoreQueryAsync(
            "SELECT actual_state_desc, desired_state_desc, readonly_reason, interval_length_minutes FROM sys.database_query_store_options;",
            [], reader => new QueryStoreState(identity.ObjectId.Value, reader.GetString(0), reader.GetString(1),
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

    internal static QueryStoreRequest BuildQueryStoreRequest(string schema, string name, string? since, string? until,
        int? limit, string? sortBy, DateTimeOffset now)
    {
        ValidateMetadataIdentifier(schema, nameof(schema));
        ValidateMetadataIdentifier(name, nameof(name));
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
        return new(schema, name, start.ToUniversalTime(), end.ToUniversalTime(), limit ?? 10, sort);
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
        "cpu" => "total_cpu_ms",
        "logical_reads" => "total_logical_reads_pages",
        "memory" => "max_memory_grant_mb",
        "executions" => "execution_count",
        _ => throw new SqlMcpException(ErrorCodes.ConfigInvalid,
            "sortBy must be total_duration, avg_duration, cpu, logical_reads, memory, or executions.")
    };

    internal static string BuildQueryStoreSummarySql(string sortBy)
    {
        var sortColumn = QueryStoreSortColumn(sortBy);
        return $$"""
            WITH aggregated AS (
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
                    first_interval_start=MIN(I.start_time), last_interval_end=MAX(I.end_time)
                FROM sys.query_store_query Q
                JOIN sys.query_store_plan P ON P.query_id=Q.query_id
                JOIN sys.query_store_runtime_stats R ON R.plan_id=P.plan_id
                JOIN sys.query_store_runtime_stats_interval I ON I.runtime_stats_interval_id=R.runtime_stats_interval_id
                WHERE Q.object_id=@objectId AND I.start_time<@until AND I.end_time>@since
                    AND R.first_execution_time<@until AND R.last_execution_time>=@since AND R.count_executions>0
                GROUP BY Q.query_id, P.plan_id, R.execution_type
            ), selected AS (
                SELECT TOP (@take) * FROM aggregated
                ORDER BY {{sortColumn}} DESC, query_id, plan_id, execution_type
            )
            SELECT A.*, query_text_snippet=LEFT(T.query_sql_text,512), query_text_bytes=DATALENGTH(T.query_sql_text)
            FROM selected A
            JOIN sys.query_store_query Q ON Q.query_id=A.query_id
            LEFT JOIN sys.query_store_query_text T ON T.query_text_id=Q.query_text_id
            ORDER BY A.{{sortColumn}} DESC, A.query_id, A.plan_id, A.execution_type;
            """;
    }

    internal const string QueryStorePlanSql = """
        SELECT Q.query_id, P.is_forced_plan, plan_bytes=DATALENGTH(P.query_plan),
            plan_xml=CASE WHEN DATALENGTH(P.query_plan)<=@maxPlanBytes THEN P.query_plan ELSE NULL END
        FROM sys.query_store_plan P JOIN sys.query_store_query Q ON Q.query_id=P.query_id
        WHERE P.plan_id=@planId AND Q.object_id=@objectId;
        """;

    internal sealed record QueryStoreRequest(string Schema, string Name, DateTimeOffset Since, DateTimeOffset Until, int Limit, string SortBy);
    private sealed record QueryStoreState(int ObjectId, string ActualState, string DesiredState, int ReadonlyReason, long IntervalLengthMinutes);
}
