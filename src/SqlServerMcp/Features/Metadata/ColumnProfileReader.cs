using System.Data;
using System.Data.Common;
using System.Globalization;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Sql;
using static SqlServerMcp.Core.SqlText;

namespace SqlServerMcp.Features.Metadata;

internal sealed class ColumnProfileReader(SqlQueryReader sqlReader, CompiledTarget boundTarget)
{
    internal Task<List<ColumnMatchRow>> ReadColumnMatchesAsync(
        string column, bool exact, int offset, int queryLimit, CancellationToken cancellationToken)
    {
        var sql = $"""
                   SELECT
                       schema_name=S.name,
                       object_name=O.name,
                       object_type=O.type,
                       object_type_desc=O.type_desc,
                       column_name=C.name,
                       data_type=T.name,
                       max_length=C.max_length,
                       precision=C.precision,
                       scale=C.scale,
                       is_nullable=C.is_nullable,
                       column_id=C.column_id,
                       description=CONVERT(NVARCHAR(4000), EP.value)
                   FROM sys.columns C
                   INNER JOIN sys.objects O ON O.object_id=C.object_id
                   INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                   INNER JOIN sys.types T ON T.user_type_id=C.user_type_id
                   LEFT JOIN sys.extended_properties EP ON EP.class=1
                       AND EP.major_id=C.object_id
                       AND EP.minor_id=C.column_id
                       AND EP.name=N'MS_Description'
                   WHERE O.type IN (N'U', N'V')
                       AND O.is_ms_shipped=0
                       AND C.name {(exact ? "= @column" : "LIKE @column")}
                   ORDER BY C.name, S.name, O.name, C.column_id
                   OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY;
                   """;

        var parameterValue = exact ? column : $"%{column}%";
        return sqlReader.QueryAsync(
            sql,
            [
                new("@limit", SqlDbType.Int, queryLimit),
                new("@offset", SqlDbType.Int, offset),
                new("@column", SqlDbType.NVarChar, parameterValue, 256)
            ],
            reader => new ColumnMatchRow(
                reader.GetString("schema_name"),
                reader.GetString("object_name"),
                reader.GetString("object_type"),
                reader.GetString("object_type_desc"),
                reader.GetString("column_name"),
                reader.GetString("data_type"),
                reader.GetInt16("max_length"),
                reader.GetByte("precision"),
                reader.GetByte("scale"),
                reader.GetBoolean("is_nullable"),
                reader.GetInt32("column_id"),
                reader.GetNullableString("description")),
            cancellationToken);
    }

    internal async Task<ProfileColumnMetadata?> ReadProfileColumnMetadataAsync(
        int objectId, string column, CancellationToken cancellationToken)
    {
        const string metadataSql = """
                                   SELECT TOP 1
                                       data_type=T.name,
                                       max_length=C.max_length,
                                       precision=C.precision,
                                       scale=C.scale,
                                       is_nullable=C.is_nullable
                                   FROM sys.columns C
                                   INNER JOIN sys.types T ON T.user_type_id=C.user_type_id
                                   WHERE C.object_id=@objectId AND C.name=@column;
                                   """;
        var metadataRows = await sqlReader.QueryAsync(
            metadataSql,
            [
                new("@objectId", SqlDbType.Int, objectId),
                new("@column", SqlDbType.NVarChar, column, 128)
            ],
            reader => new ProfileColumnMetadata(
                reader.GetString("data_type"),
                reader.GetInt16("max_length"),
                reader.GetByte("precision"),
                reader.GetByte("scale"),
                reader.GetBoolean("is_nullable")),
            cancellationToken);
        return metadataRows.SingleOrDefault();
    }

    private static (string QualifiedObject, string QuotedColumn, string TextExpression) ColumnProfileExpressions(
        DbObjectInfo dbObject, string column)
    {
        var qualifiedObject = $"{QuoteIdentifier(dbObject.Schema)}.{QuoteIdentifier(dbObject.Name)}";
        var quotedColumn = QuoteIdentifier(column);
        var textExpression = $"CONVERT(NVARCHAR(MAX), {quotedColumn})";
        return (qualifiedObject, quotedColumn, textExpression);
    }

    internal async Task<object> ReadColumnStatisticsAsync(
        DbObjectInfo dbObject, string column, int? declaredMaxCharacters, string? normalizedFormat,
        CancellationToken cancellationToken)
    {
        var (qualifiedObject, quotedColumn, textExpression) = ColumnProfileExpressions(dbObject, column);
        var atLimitExpression = declaredMaxCharacters is > 0
            ? $"CASE WHEN LEN({textExpression}) >= @declaredMaxCharacters THEN 1 ELSE 0 END"
            : "0";
        var invalidExpression = normalizedFormat switch
        {
            "json" => $"CASE WHEN {quotedColumn} IS NOT NULL AND NULLIF(LTRIM(RTRIM({textExpression})), N'') IS NOT NULL AND ISJSON({textExpression})=0 THEN 1 ELSE 0 END",
            "numeric" => $"CASE WHEN {quotedColumn} IS NOT NULL AND NULLIF(LTRIM(RTRIM({textExpression})), N'') IS NOT NULL AND TRY_CONVERT(DECIMAL(38,10), {textExpression}) IS NULL THEN 1 ELSE 0 END",
            "csv" => $"CASE WHEN {quotedColumn} IS NOT NULL AND (LEN({textExpression})-LEN(REPLACE({textExpression}, N'\"', N'')))%2<>0 THEN 1 ELSE 0 END",
            _ => "0"
        };
        var aggregateSql = $"""
                            SELECT
                                total_count=COUNT_BIG(1),
                                null_count=SUM(CONVERT(BIGINT, CASE WHEN {quotedColumn} IS NULL THEN 1 ELSE 0 END)),
                                empty_count=SUM(CONVERT(BIGINT, CASE WHEN {quotedColumn} IS NOT NULL AND LEN(LTRIM(RTRIM({textExpression})))=0 THEN 1 ELSE 0 END)),
                                min_length=MIN(CASE WHEN {quotedColumn} IS NULL THEN NULL ELSE LEN({textExpression}) END),
                                max_length=MAX(CASE WHEN {quotedColumn} IS NULL THEN NULL ELSE LEN({textExpression}) END),
                                avg_length=AVG(CONVERT(DECIMAL(18,2), CASE WHEN {quotedColumn} IS NULL THEN NULL ELSE LEN({textExpression}) END)),
                                at_limit_count=SUM(CONVERT(BIGINT, {atLimitExpression})),
                                invalid_format_count=SUM(CONVERT(BIGINT, {invalidExpression}))
                            FROM {qualifiedObject};
                            """;
        var aggregateParameters = declaredMaxCharacters is > 0
            ? new[] { new QueryArgument("@declaredMaxCharacters", SqlDbType.Int, declaredMaxCharacters.Value) }
            : [];
        return (await sqlReader.QueryAsync(
            aggregateSql,
            aggregateParameters,
            reader => new
            {
                totalCount = GetNullableInt64(reader, "total_count") ?? 0,
                nullCount = GetNullableInt64(reader, "null_count") ?? 0,
                emptyCount = GetNullableInt64(reader, "empty_count") ?? 0,
                minLength = reader.GetNullableInt32("min_length"),
                maxLength = reader.GetNullableInt32("max_length"),
                averageLength = GetNullableDecimal(reader, "avg_length"),
                atLimitCount = GetNullableInt64(reader, "at_limit_count") ?? 0,
                invalidFormatCount = GetNullableInt64(reader, "invalid_format_count") ?? 0
            },
            cancellationToken)).Single();
    }

    internal Task<List<object>> ReadColumnLengthsAsync(
        DbObjectInfo dbObject, string column, CancellationToken cancellationToken)
    {
        var (qualifiedObject, quotedColumn, textExpression) = ColumnProfileExpressions(dbObject, column);
        var distributionSql = $"""
                              SELECT TOP (100)
                                  value_length=LEN({textExpression}),
                                  value_count=COUNT_BIG(1)
                              FROM {qualifiedObject}
                              WHERE {quotedColumn} IS NOT NULL
                              GROUP BY LEN({textExpression})
                              ORDER BY value_length;
                              """;
        return sqlReader.QueryAsync<object>(
            distributionSql,
            [],
            reader => new
            {
                length = reader.GetNullableInt32("value_length"),
                count = GetNullableInt64(reader, "value_count") ?? 0
            },
            cancellationToken);
    }

    internal Task<List<object>> ReadColumnSamplesAsync(
        DbObjectInfo dbObject, string column, int effectiveSampleLimit, CancellationToken cancellationToken)
    {
        var (qualifiedObject, quotedColumn, textExpression) = ColumnProfileExpressions(dbObject, column);
        var sampleSql = $"""
                        SELECT TOP (@sampleLimit)
                            sample_value=LEFT({textExpression}, @maxTextLength),
                            value_length=LEN({textExpression})
                        FROM {qualifiedObject}
                        WHERE {quotedColumn} IS NOT NULL
                        ORDER BY LEN({textExpression}) DESC, LEFT({textExpression}, @maxTextLength);
                        """;
        return sqlReader.QueryAsync<object>(
            sampleSql,
            [
                new("@sampleLimit", SqlDbType.Int, effectiveSampleLimit),
                new("@maxTextLength", SqlDbType.Int, boundTarget.Limits.MaxTextLength)
            ],
            reader => new
            {
                value = reader.GetNullableString("sample_value"),
                length = reader.GetNullableInt32("value_length")
            },
            cancellationToken);
    }

    private static long? GetNullableInt64(DbDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal)
            ? null
            : Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    private static decimal? GetNullableDecimal(DbDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal)
            ? null
            : Convert.ToDecimal(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }
}
