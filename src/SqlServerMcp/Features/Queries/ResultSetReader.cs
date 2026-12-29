using System.Data;
using System.Data.Common;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using static SqlServerMcp.Sql.QueryResults;

namespace SqlServerMcp.Features.Queries;

internal sealed class ResultSetReader(ExecutionLimits limits)
{
    internal async Task<ReadonlyResultSet> ReadResultSetAsync(
        DbDataReader reader, int maxRows, int offset, bool includeColumnTypes, string rowFormat,
        long estimatedBytes, CancellationToken cancellationToken)
    {
        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        var keys = QueryResultShape.BuildColumnKeys(names);
        var schema = includeColumnTypes ? reader.GetColumnSchema() : null;
        var columns = new object[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            columns[i] = BuildResultColumn(names[i], keys[i], i, reader.GetDataTypeName(i), schema?[i]);
        }

        var rows = new List<object>();
        var truncation = new QueryValueTruncationInfo();
        var rowLimitTruncated = false;
        var resultLimitBytes = limits.MaxResultMb * 1024L * 1024L;
        var sourceRowIndex = 0;
        while (await reader.ReadAsync(cancellationToken))
        {
            if (sourceRowIndex++ < offset)
            {
                continue;
            }

            if (rows.Count >= maxRows)
            {
                rowLimitTruncated = true;
                break;
            }

            if (rowFormat == "compact")
            {
                var values = new object?[names.Length];
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = ReadCell(i);
                }

                rows.Add(values);
            }
            else
            {
                var fields = new Dictionary<string, object?>(names.Length, StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < keys.Length; i++)
                {
                    fields[keys[i]] = ReadCell(i);
                }

                rows.Add(fields);
            }

            if (estimatedBytes > resultLimitBytes)
            {
                throw new SqlMcpException(
                    ErrorCodes.ResultTooLarge,
                    "Query result exceeded configured maxResultMb.",
                    $"Estimated payload exceeded {limits.MaxResultMb} MB.",
                    "Reduce selected columns, add filters, or lower maxRows.");
            }
        }

        object? ReadCell(int ordinal)
        {
            var value = ReadValue(reader, ordinal, truncation);
            estimatedBytes += EstimateBytes(value);
            return value;
        }

        return new ReadonlyResultSet(columns, rows, rowLimitTruncated, truncation.TextValuesTruncated,
            truncation.ColumnsWithTruncatedText.OrderBy(column => column).ToArray(), estimatedBytes);
    }

    private object? ReadValue(DbDataReader reader, int ordinal, QueryValueTruncationInfo truncation)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        var dataType = reader.GetDataTypeName(ordinal);
        if (dataType.Contains("binary", StringComparison.OrdinalIgnoreCase)
            || dataType.Equals("image", StringComparison.OrdinalIgnoreCase))
        {
            var length = reader.GetBytes(ordinal, 0, null, 0, 0);
            return $"<binary length={length}>";
        }

        var value = reader.GetValue(ordinal);
        return value switch
        {
            string text => TruncateText(text, reader.GetName(ordinal), truncation),
            DateTime dateTime => dateTime.ToString("O"),
            DateTimeOffset dateTimeOffset => dateTimeOffset.ToString("O"),
            TimeSpan timeSpan => timeSpan.ToString(),
            Guid guid => guid.ToString(),
            _ => value
        };
    }

    private string TruncateText(string text, string columnName, QueryValueTruncationInfo truncation)
    {
        if (text.Length <= limits.MaxTextLength)
        {
            return text;
        }

        truncation.TextValuesTruncated++;
        truncation.ColumnsWithTruncatedText.Add(columnName);
        return QueryResultShape.TruncateText(text, limits.MaxTextLength);
    }
}
