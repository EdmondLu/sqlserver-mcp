using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Core;

internal static class SqlErrorCatalog
{
    internal static string ClassifySqlError(int number)
    {
        return number switch
        {
            207 => ErrorCodes.SqlInvalidColumn,
            208 => ErrorCodes.SqlInvalidObject,
            8180 => ErrorCodes.SqlRemotePrepareFailed,
            209 => ErrorCodes.SqlAmbiguousColumn,
            130 or 144 or 8124 => ErrorCodes.SqlAggregateUsageError,
            8120 => ErrorCodes.SqlUngroupedSelectColumn,
            8127 => ErrorCodes.SqlUngroupedOrderByColumn,
            8711 => ErrorCodes.SqlOrderedAggregateConflict,
            9829 => ErrorCodes.SqlStringAggOverflow,
            1205 => ErrorCodes.SqlDeadlockVictim,
            2715 => ErrorCodes.SqlInvalidType,
            229 or 262 or 297 or 300 or 8189 => ErrorCodes.SqlServerPermissionRequired,
            201 or 8144 => ErrorCodes.SqlParameterMismatch,
            102 or 156 => ErrorCodes.SqlSyntaxError,
            13609 => ErrorCodes.SqlInvalidJson,
            206 or 241 or 242 or 245 or 529 or 8114 or 8115 => ErrorCodes.SqlTypeConversionError,
            451 or 468 or 4191 => ErrorCodes.SqlCollationConflict,
            >= 7300 and <= 7399 => ErrorCodes.SqlLinkedServerError,
            557 => ErrorCodes.SqlFunctionExecutionRestricted,
            _ => ErrorCodes.UnknownError
        };
    }

    internal static string? BuildSqlErrorHint(string errorCode)
    {
        return errorCode switch
        {
            ErrorCodes.SqlTimeout => "Narrow time or ID filters first. For read-only queries, batches and estimated plans, timeoutSeconds can be increased up to limits.maxCommandTimeoutSeconds.",
            ErrorCodes.SqlConnectionFailed => SqlConnectionFailure.Stop + SqlConnectionFailure.UnknownAdvice,
            ErrorCodes.SqlInvalidObject => "Use find_objects with resolve to find the intended table, view, procedure, or function.",
            ErrorCodes.SqlInvalidColumn => "Use describe_table or find_objects with column to inspect available columns.",
            ErrorCodes.SqlRemotePrepareFailed => "SQL Server could not prepare a remote OPENQUERY or parameterized statement (sp_prepare). Inspect the embedded invalid column or object message and verify the remote schema and columns inside OPENQUERY. Use describe_table for local objects.",
            ErrorCodes.SqlAmbiguousColumn => "Qualify the ambiguous column with its table alias, for example A.create_time.",
            ErrorCodes.SqlAggregateUsageError => "SQL Server disallows nested aggregates or subqueries inside an aggregate or GROUP BY, and mixing outer and local columns inside a correlated aggregate. Pre-compute the expression in a CTE, derived table, CROSS APPLY or OUTER APPLY.",
            ErrorCodes.SqlUngroupedSelectColumn => "SELECT references an ungrouped column. Remove it or aggregate it at the intended grain. Extra GROUP BY keys can split groups.",
            ErrorCodes.SqlUngroupedOrderByColumn => "ORDER BY references an ungrouped column. Sort by a grouping key or an aggregate alias. Extra GROUP BY keys can split groups.",
            ErrorCodes.SqlOrderedAggregateConflict => "STRING_AGG calls with WITHIN GROUP in the same query scope have incompatible ORDER BY clauses. Align the sort expressions and directions or split the aggregates into separate CTEs or subqueries.",
            ErrorCodes.SqlStringAggOverflow => "STRING_AGG exceeded 8,000 bytes. Cast the input expression to NVARCHAR(MAX) inside STRING_AGG using CAST(... AS NVARCHAR(MAX)) or CONVERT(NVARCHAR(MAX), ...).",
            ErrorCodes.SqlDeadlockVictim => "SQL Server chose this query as a deadlock victim. Retry the read-only query. Consider WITH (NOLOCK) only if dirty reads are acceptable for diagnostics.",
            ErrorCodes.SqlInvalidType => "Use validate_tsql with script to verify referenced user-defined types.",
            ErrorCodes.SqlParameterMismatch => "Inspect the target procedure parameters or validate the T-SQL script.",
            ErrorCodes.SqlSyntaxError => "Use validate_tsql with script for line-and-column syntax diagnostics.",
            ErrorCodes.SqlInvalidJson => "Inspect the source with ISJSON or read_lob. For JSON_VALUE/OPENJSON, pass CASE WHEN ISJSON(payload)=1 THEN payload ELSE NULL END and report invalid rows separately; a WHERE predicate alone does not guarantee evaluation order.",
            ErrorCodes.SqlTypeConversionError => "Inspect actual column data types with describe_table or describe_query_result before casting or joining (for example uniqueidentifier vs bigint/nvarchar). Use TRY_CONVERT/TRY_CAST when dirty text rows may exist.",
            ErrorCodes.SqlCollationConflict => "Use a common collation (e.g. COLLATE DATABASE_DEFAULT) for comparisons, joins or STRING_AGG inputs. For UNION ALL, apply it to the text column at the same position in each branch.",
            ErrorCodes.SqlLinkedServerError => "SQL Server's OLE DB / linked-server provider rejected the remote query or metadata request. Verify the remote catalog/schema inside OPENQUERY and check linked-server connectivity.",
            ErrorCodes.SqlFunctionExecutionRestricted => "SQL Server rejected an operation inside a referenced function. Inspect the function and its dependencies with get_module_definition and get_dependencies using direction=callees (replaces get_callees). Repeating SHOWPLAN or relaxing the MCP read-only guard will not repair the function.",
            ErrorCodes.SqlServerPermissionRequired => "SQL Server denied the submitted query. Call health_check to inspect effective SQL permissions separately from MCP policy, including server state or trace permissions for sys.traces.",
            _ => null
        };
    }

    internal static string[] BuildSqlErrorSuggestions(string errorCode, int? maxCommandTimeoutSeconds = null)
    {
        return errorCode switch
        {
            ErrorCodes.SqlTimeout => [
                "Filter by time or ID before applying CROSS APPLY sys.dm_exec_sql_text.",
                "Use get_query_store_summary for historical workload diagnostics.",
                $"For tools supporting timeoutSeconds, request up to {maxCommandTimeoutSeconds?.ToString() ?? "limits.maxCommandTimeoutSeconds"} seconds."
            ],
            ErrorCodes.SqlConnectionFailed => [SqlConnectionFailure.Stop + SqlConnectionFailure.UnknownAdvice],
            ErrorCodes.SqlInvalidObject => ["Call find_objects with resolve set to the reported object name."],
            ErrorCodes.SqlInvalidColumn => ["Call describe_table for the source object.", "Call find_objects with column set to the reported column name."],
            ErrorCodes.SqlRemotePrepareFailed => ["Check the underlying provider error and column names inside OPENQUERY.", "For local objects, compare sp_prepare parameters and columns with describe_table."],
            ErrorCodes.SqlAmbiguousColumn => ["Use the intended table alias (for example A.create_time) in SELECT, JOIN, WHERE and ORDER BY."],
            ErrorCodes.SqlAggregateUsageError => ["Move the inner calculation into a CTE or CROSS APPLY and aggregate its result column in the outer query."],
            ErrorCodes.SqlUngroupedSelectColumn => ["For the latest date per group, select MAX(event_date) instead of event_date."],
            ErrorCodes.SqlUngroupedOrderByColumn => ["For totals, select SUM(amount) AS total and use ORDER BY total DESC."],
            ErrorCodes.SqlOrderedAggregateConflict => ["Use identical WITHIN GROUP (ORDER BY ...) clauses or join separately aggregated CTEs."],
            ErrorCodes.SqlStringAggOverflow => ["Use STRING_AGG(CAST(value AS NVARCHAR(MAX)), N',') so the input is widened before aggregation."],
            ErrorCodes.SqlDeadlockVictim => ["Retry the read-only query after a short delay. If deadlocks recur, narrow the read or inspect blocking."],
            ErrorCodes.SqlInvalidType => ["Call validate_tsql with script and inspect unresolved types."],
            ErrorCodes.SqlParameterMismatch => ["Compare supplied arguments with the module parameter definition."],
            ErrorCodes.SqlSyntaxError => ["Call validate_tsql with script to get parser diagnostics."],
            ErrorCodes.SqlTypeConversionError => ["Call describe_table on the joined/filtered tables to verify column data types.", "Use TRY_CONVERT instead of implicit conversion when scanning text columns."],
            ErrorCodes.SqlCollationConflict => [
                "Add COLLATE DATABASE_DEFAULT to the conflicting string expression.",
                "For UNION ALL, use the same collation in each branch, for example label COLLATE DATABASE_DEFAULT AS label."
            ],
            ErrorCodes.SqlLinkedServerError => ["Inspect the remote schema/object inside OPENQUERY."],
            ErrorCodes.SqlServerPermissionRequired => ["Call health_check and inspect permissions.sqlServerEffectivePermissions, permissions.mcpPolicy, and permissions.serverLevelDmvAccess.blockedBy."],
            _ => []
        };
    }
}
