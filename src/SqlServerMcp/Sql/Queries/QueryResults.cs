using System.Data.Common;
using System.Text;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Runtime;
using static SqlServerMcp.Core.SearchPaging;

namespace SqlServerMcp.Sql;

internal static class QueryResults
{
    internal static string NormalizeRowFormat(string? rowFormat)
    {
        return rowFormat switch
        {
            null or "objects" => "objects",
            "compact" or "array" => "compact",
            _ => throw new SqlMcpException(ErrorCodes.ConfigInvalid, "rowFormat must be one of: objects, compact.")
        };
    }

    internal static object BuildResultColumn(string name, string key, int ordinal, string dataType, DbColumn? schema)
    {
        if (schema is null)
        {
            return new { name, key, ordinal, dataType };
        }

        var type = dataType.ToLowerInvariant();
        var maxLength = schema.ColumnSize;
        // SqlClient uses 255 (byte.MaxValue) as a sentinel when precision or scale does not apply.
        var precision = schema.NumericPrecision == byte.MaxValue ? null : schema.NumericPrecision;
        var scale = schema.NumericScale == byte.MaxValue ? null : schema.NumericScale;
        // SqlClient reports (max) as the provider's largest character or byte count.
        if ((type == "nvarchar" && maxLength > 4000) || (type is ("varchar" or "varbinary") && maxLength > 8000))
        {
            maxLength = -1;
        }

        var sqlType = type switch
        {
            "nvarchar" or "varchar" or "varbinary" when maxLength == -1 => $"{type}(max)",
            "nchar" or "nvarchar" or "char" or "varchar" or "binary" or "varbinary" when maxLength > 0 => $"{type}({maxLength})",
            "decimal" or "numeric" when precision is not null && scale is not null => $"{type}({precision},{scale})",
            "datetime2" or "datetimeoffset" or "time" when scale is not null => $"{type}({scale})",
            _ => dataType
        };

        return new { name, key, ordinal, dataType, sqlType, nullable = schema.AllowDBNull, maxLength, precision, scale };
    }

    internal static object BuildReadonlyQueryResult(
        IReadOnlyList<object> columns,
        IReadOnlyList<object> rows,
        bool truncated,
        string? cursor,
        string? nextCursor,
        bool rowLimitTruncated,
        int textValuesTruncated,
        string[] columnsWithTruncatedText,
        int maxRows,
        int maxTextLength,
        int maxResultMb,
        long estimatedBytes,
        string? truncationReason,
        string? hint,
        string sql,
        IReadOnlyDictionary<string, object?>? requestParameters,
        object[] parameterSummaries,
        long elapsedMs,
        SqlSourceFile? sourceFile = null,
        string rowFormat = "objects",
        bool includeColumnTypes = false,
        int? timeoutSeconds = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null,
        string? connection = null,
        string? database = null)
    {
        Dictionary<string, object?>? nextRequest = null;
        if (rowLimitTruncated)
        {
            nextRequest = new()
            {
                ["connection"] = connection,
                ["database"] = database,
                ["sql"] = sourceFile is null ? sql : null,
                ["sqlFile"] = sourceFile?.Path,
                ["rowFormat"] = rowFormat,
                ["includeColumnTypes"] = includeColumnTypes,
                ["timeoutSeconds"] = timeoutSeconds,
                ["parameters"] = requestParameters,
                ["maxRows"] = maxRows,
                ["cursor"] = nextCursor
            };
            if (templateValues is { Count: > 0 })
            {
                nextRequest["templateValues"] = templateValues;
            }

            if (sessionContext is { Count: > 0 })
            {
                nextRequest["sessionContext"] = sessionContext;
            }
        }

        return new
        {
            sourceFile,
            rowFormat,
            columns,
            rows,
            rowCount = rows.Count,
            truncated,
            cursor,
            nextCursor,
            hasMore = rowLimitTruncated,
            requiresDeterministicOrder = rowLimitTruncated,
            resultInfo = BuildResultInfo(
                rows.Count,
                maxRows,
                truncated,
                hint,
                truncationReason),
            truncation = new
            {
                rowLimitTruncated,
                textValuesTruncated,
                columnsWithTruncatedText,
                maxRows,
                maxTextLength,
                maxResultMb,
                estimatedBytes,
                reason = truncationReason,
                hint
            },
            nextRequest,
            parameters = parameterSummaries,
            elapsedMs
        };
    }

    internal static object BuildReadonlyBatchResult(
        object[] lastColumns,
        IReadOnlyList<object> lastRows,
        IReadOnlyList<object> resultSets,
        int resultSetCount,
        int totalRowCount,
        bool rowLimitTruncated,
        int textValuesTruncated,
        string[] columnsWithTruncatedText,
        int maxRowsPerResultSet,
        int maxRowsCap,
        int maxTextLength,
        int maxResultMb,
        long estimatedBytes,
        string? truncationReason,
        object[] parameterSummaries,
        long elapsedMs,
        SqlSourceFile? sourceFile = null,
        string rowFormat = "objects",
        string? connection = null,
        string? database = null)
    {
        var truncated = rowLimitTruncated || textValuesTruncated > 0;
        var hint = rowLimitTruncated
            ? "Reuse the original batch with filters or raise maxRows within the cap. Temporary state is per execution, so batches have no cursor."
            : textValuesTruncated > 0
                ? "Use read_lob for complete or chunked LOB values."
                : null;
        var nextRequest = rowLimitTruncated
            ? new
            {
                connection,
                database,
                maxRows = Math.Min(maxRowsPerResultSet * 2, maxRowsCap)
            }
            : null;
        var isSingleResultSet = resultSetCount == 1;
        return new
        {
            sourceFile,
            rowFormat,
            columns = isSingleResultSet ? lastColumns : null,
            rows = isSingleResultSet ? lastRows : null,
            rowCount = isSingleResultSet ? lastRows.Count : (int?)null,
            resultSets = isSingleResultSet ? null : resultSets,
            resultSetCount,
            totalRowCount,
            transactionRolledBack = true,
            businessWritesAllowed = false,
            truncated,
            resultInfo = BuildResultInfo(
                totalRowCount,
                maxRowsPerResultSet * Math.Max(resultSetCount, 1),
                truncated,
                hint,
                truncationReason),
            truncation = new
            {
                resultSetCount,
                rowLimitTruncated,
                textValuesTruncated,
                columnsWithTruncatedText,
                maxRowsPerResultSet,
                maxTextLength,
                maxResultMb,
                estimatedBytes,
                reason = truncationReason,
                hint
            },
            nextRequest,
            parameters = parameterSummaries,
            elapsedMs
        };
    }

    internal static void EnsureLobResponseWithinLimit(object response, SqlServerMcpOptions options,
        MeasureResponse measureResponse, string? login = null, long elapsedMs = 0)
    {
        if (measureResponse(response, options, login, elapsedMs)
            > options.Limits.MaxResultMb * 1024L * 1024L)
        {
            throw new SqlMcpException(ErrorCodes.ResultTooLarge,
                "LOB response exceeded the configured result byte limit.",
                null, "Reduce chunkSize, search context/matches, or disable report inspection.");
        }

    }

    internal static long EstimateBytes(object? value)
    {
        if (value is null)
        {
            return 4;
        }

        return Encoding.UTF8.GetByteCount(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
    }

    internal sealed class QueryValueTruncationInfo
    {
        public int TextValuesTruncated { get; set; }

        public HashSet<string> ColumnsWithTruncatedText { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}

internal sealed record ReadonlyResultSet(
    object[] Columns,
    List<object> Rows,
    bool RowLimitTruncated,
    int TextValuesTruncated,
    string[] ColumnsWithTruncatedText,
    long EstimatedBytes)
{
    internal object ToBatchResultSet(int index, int maxRows, int maxTextLength)
    {
        return new
        {
            index,
            columns = Columns,
            rows = Rows,
            rowCount = Rows.Count,
            truncated = RowLimitTruncated || TextValuesTruncated > 0,
            truncation = new
            {
                rowLimitTruncated = RowLimitTruncated,
                textValuesTruncated = TextValuesTruncated,
                columnsWithTruncatedText = ColumnsWithTruncatedText,
                maxRows,
                maxTextLength
            }
        };
    }
}
