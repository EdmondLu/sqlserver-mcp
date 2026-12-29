using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Runtime;
using static SqlServerMcp.Core.SearchPaging;
using static SqlServerMcp.Core.SqlText;
using static SqlServerMcp.Sql.ColumnSuggestions;
using static SqlServerMcp.Sql.ErrorReferences;
using static SqlServerMcp.Sql.ModuleOutline;
using static SqlServerMcp.Sql.ObjectModels;
using static SqlServerMcp.Sql.ObjectNames;
using static SqlServerMcp.Sql.QueryResults;
using static SqlServerMcp.Sql.TableDescription;
using static SqlServerMcp.Sql.TextSearchTargets;
using static SqlServerMcp.Sql.UsageSearch;

namespace SqlServerMcp.Sql;

public sealed partial class SqlMetadataService
{

    private static bool? ReadNullablePermission(int? value) => value switch
    {
        1 => true,
        0 => false,
        _ => null
    };

    private readonly SqlServerMcpOptions _options;
    private readonly SqlConnectionFactory _connectionFactory;
    private readonly ReadonlySqlGuard _sqlGuard;
    private readonly DdlDeploymentSqlGuard _deploymentGuard;
    internal TargetMetadataCache<UsageModuleSource, DependencyEdge> MetadataCache { get; } = new();

    public SqlMetadataService(
        SqlServerMcpOptions options,
        SqlConnectionFactory connectionFactory,
        ReadonlySqlGuard sqlGuard,
        MeasureResponse measureResponse,
        DdlDeploymentSqlGuard? deploymentGuard = null)
    {
        _options = options;
        _connectionFactory = connectionFactory;
        MeasureResponse = measureResponse ?? throw new ArgumentNullException(nameof(measureResponse));
        LowCodeReader = new LowCodeReader(connectionFactory.OpenConnectionAsync, options.Limits);
        _sqlGuard = sqlGuard;
        _deploymentGuard = deploymentGuard ?? new DdlDeploymentSqlGuard(options);
    }

    internal SqlServerMcpOptions Options => _options;
    internal MeasureResponse MeasureResponse { get; }
    internal string CurrentDatabase => _connectionFactory.CurrentDatabase;

    internal void ClearMetadataCaches() => MetadataCache.Clear();

    internal void ClearDatabaseMetadataCaches(string database) => MetadataCache.Clear(database);

    internal static (string Sql, List<SqlParameter> Parameters) BuildFindObjectsQuery(FindObjectsFilter filter)
    {
        var orderBy = filter.SortBy switch
        {
            "modify_date" => "modify_date DESC, schema_name, object_name",
            "name" => "schema_name, object_name",
            _ => "matched_object_name DESC, matched_schema_name DESC, matched_description DESC, object_name, schema_name"
        };

        var parameters = new List<SqlParameter>();
        var typePredicates = BuildInPredicate("O.type", "type", filter.ObjectTypeCodes, parameters);
        var dateFilter = string.Empty;
        if (filter.ModifiedSince is { } modifiedSince && filter.Since is { } since)
        {
            // sys.objects stores server-local time. Only convert inputs that specify an offset.
            if (modifiedSince.EndsWith('Z') || modifiedSince.AsSpan(10).ContainsAny('+', '-'))
            {
                parameters.Add(new("@modifiedSince", SqlDbType.DateTimeOffset) { Value = since });
                dateFilter = "AND O.modify_date >= CONVERT(datetime2, SWITCHOFFSET(@modifiedSince, DATEPART(TZOFFSET, SYSDATETIMEOFFSET())))";
            }
            else
            {
                parameters.Add(new("@modifiedSince", SqlDbType.DateTime2) { Value = since.DateTime });
                dateFilter = "AND O.modify_date >= @modifiedSince";
            }
        }

        var terms = SplitKeyword(filter.Keyword ?? string.Empty);
        for (var i = 0; i < terms.Count; i++)
        {
            parameters.Add(new($"@term{i}", SqlDbType.NVarChar, 4000) { Value = $"%{terms[i]}%" });
        }

        string Match(string expression) => terms.Count == 0 ? "1=0" : BuildLikeAny(expression, terms.Count);
        var matches = terms.Count == 0 ? "1=1"
            : "matched_object_name=1 OR matched_schema_name=1 OR matched_description=1 OR column_name IS NOT NULL";

        // Rank objects, not joined column rows. Only matching columns need to travel with each object.
        var sql = $"""
                   WITH candidates AS (
                       SELECT O.object_id, schema_name=S.name, object_name=O.name,
                           object_type=O.type, object_type_desc=O.type_desc,
                           parent_object=CASE WHEN O.type=N'TR' THEN OBJECT_NAME(O.parent_object_id) END,
                           O.create_date, O.modify_date,
                           description=CONVERT(NVARCHAR(4000), OEP.value),
                           matched_object_name=CASE WHEN ({Match("O.name")}) THEN 1 ELSE 0 END,
                           matched_schema_name=CASE WHEN ({Match("S.name")}) THEN 1 ELSE 0 END,
                           matched_description=CASE WHEN ({Match("CONVERT(NVARCHAR(4000), OEP.value)")}) THEN 1 ELSE 0 END,
                           M.column_id, M.column_name,
                           matched_column_name=ISNULL(M.matched_column_name, 0),
                           matched_column_description=ISNULL(M.matched_column_description, 0)
                       FROM sys.objects O
                       INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                       LEFT JOIN sys.extended_properties OEP ON OEP.class=1
                           AND OEP.major_id=O.object_id AND OEP.minor_id=0 AND OEP.name=N'MS_Description'
                       OUTER APPLY (
                           SELECT C.column_id, column_name=C.name,
                               matched_column_name=CASE WHEN ({Match("C.name")}) THEN 1 ELSE 0 END,
                               matched_column_description=CASE WHEN ({Match("CONVERT(NVARCHAR(4000), CEP.value)")}) THEN 1 ELSE 0 END
                           FROM sys.columns C
                           LEFT JOIN sys.extended_properties CEP ON CEP.class=1
                               AND CEP.major_id=C.object_id AND CEP.minor_id=C.column_id AND CEP.name=N'MS_Description'
                           WHERE C.object_id=O.object_id
                               AND ({Match("C.name")} OR {Match("CONVERT(NVARCHAR(4000), CEP.value)")})
                       ) M
                       WHERE O.is_ms_shipped=0 AND {typePredicates} {dateFilter}
                   ), ranked AS (
                       SELECT *, object_rank=DENSE_RANK() OVER (ORDER BY {orderBy}, object_id)
                       FROM candidates WHERE {matches}
                   )
                   SELECT TOP ({FindObjectsScanLimit + 1}) * FROM ranked
                   WHERE object_rank > @offset AND object_rank <= @lastRank
                   ORDER BY object_rank, column_id;
                   """;
        return (sql, parameters);
    }

    internal Task<List<ObjectMatchRow>> ReadObjectMatchesAsync(
        FindObjectsFilter filter, int offset, int effectiveLimit, CancellationToken cancellationToken)
    {
        var query = BuildFindObjectsQuery(filter);
        query.Parameters.Add(new("@offset", SqlDbType.Int) { Value = offset });
        query.Parameters.Add(new("@lastRank", SqlDbType.BigInt) { Value = (long)offset + effectiveLimit + 1 });

        return QueryAsync(query.Sql, query.Parameters, reader => new ObjectMatchRow(
            reader.GetInt32("object_id"),
            reader.GetString("schema_name"),
            reader.GetString("object_name"),
            reader.GetString("object_type"),
            reader.GetString("object_type_desc"),
            reader.GetNullableString("description"),
            reader.GetNullableString("parent_object"),
            reader.GetDateTime("create_date"),
            reader.GetDateTime("modify_date"),
            reader.GetNullableString("column_name"),
            reader.GetBooleanFromInt("matched_object_name"),
            reader.GetBooleanFromInt("matched_schema_name"),
            reader.GetBooleanFromInt("matched_description"),
            reader.GetBooleanFromInt("matched_column_name"),
            reader.GetBooleanFromInt("matched_column_description")),
            cancellationToken);
    }

    // Shared with SQL error 208 suggestions, which only need the ranked names.
    internal async Task<(string Schema, string Name, ObjectResolutionCandidate[] Candidates, int Scanned, bool Truncated)>
        ReadObjectCandidatesAsync(
            string name, string? schema, string[]? objectTypes, int? limit, CancellationToken cancellationToken)
    {
        var (resolvedDatabase, requestedSchema, requestedName) = _options.ResolveQualifiedObject(
            null,
            schema,
            name,
            "dbo",
            _connectionFactory.CurrentDatabase);
        if (!IsSafeIdentifier(requestedSchema) || !IsSafeIdentifier(requestedName))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Object reference contains an invalid identifier.",
                name);
        }

        using var _ = _connectionFactory.UseDatabase(resolvedDatabase);
        var effectiveLimit = Math.Clamp(limit ?? 10, 1, 50);
        var typeCodes = ObjectTypeMapper.MapAllTypes(objectTypes);
        var parameters = new List<SqlParameter>();
        var typePredicate = BuildInPredicate("O.type", "resolveType", typeCodes, parameters);
        const int scanLimit = 20_000;
        parameters.Add(new("@scanLimit", SqlDbType.Int) { Value = scanLimit });

        var sql = $"""
                   SELECT TOP (@scanLimit)
                       object_id=O.object_id,
                       schema_name=S.name,
                       object_name=O.name,
                       object_type=O.type,
                       object_type_desc=O.type_desc,
                       create_date=O.create_date,
                       modify_date=O.modify_date,
                       description=CONVERT(NVARCHAR(4000), EP.value)
                   FROM sys.objects O
                   INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                   LEFT JOIN sys.extended_properties EP ON EP.class=1
                       AND EP.major_id=O.object_id
                       AND EP.minor_id=0
                       AND EP.name=N'MS_Description'
                   WHERE O.is_ms_shipped=0
                       AND {typePredicate}
                   ORDER BY S.name, O.type, O.name;
                   """;

        var rows = await QueryAsync(
            sql,
            parameters,
            reader => new DbObjectInfo(
                reader.GetInt32("object_id"),
                reader.GetString("schema_name"),
                reader.GetString("object_name"),
                reader.GetString("object_type").Trim(),
                reader.GetString("object_type_desc"),
                reader.GetDateTime("create_date"),
                reader.GetDateTime("modify_date"),
                reader.GetNullableString("description")),
            cancellationToken);

        var candidates = rows
            .Select(row => BuildObjectResolutionCandidate(row, requestedSchema, requestedName))
            .Where(candidate => candidate.Score >= 150)
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.Type, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase)
            .Take(effectiveLimit)
            .ToArray();
        return (requestedSchema, requestedName, candidates, rows.Count, rows.Count >= scanLimit);
    }

    public async Task<IReadOnlyList<string>> GetSqlErrorSuggestionsAsync(
        int sqlErrorNumber,
        string message,
        string? sql,
        CancellationToken cancellationToken,
        int? lineNumber = null)
    {
        if (sqlErrorNumber == 208)
        {
            if (_options.Policy?.Has(SqlPermission.ViewDefinition) == false) return [];
            var quotedReference = QuotedReferenceRegex.Match(message);
            if (!quotedReference.Success)
            {
                return [];
            }

            var resolved = await ReadObjectCandidatesAsync(quotedReference.Groups["value"].Value, null, null, 5, cancellationToken);
            return resolved.Candidates.Select(candidate => $"{candidate.Schema}.{candidate.Name}")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        if (sqlErrorNumber != 207)
        {
            return [];
        }

        var invalidColumns = ExtractInvalidColumnNames(message);
        if (invalidColumns.Length == 0)
        {
            return [];
        }

        var currentDatabase = _connectionFactory.CurrentDatabase;
        var suggestions = await GetReferencedColumnSuggestionsAsync(invalidColumns, sql, lineNumber, currentDatabase,
            _options, async batch =>
            {
                var (scopedSql, scopedParameters) = BuildReferencedObjectColumnsQuery(batch.Objects);
                using var _ = _connectionFactory.UseDatabase(batch.Database);
                return await QueryAsync(
                    scopedSql,
                    scopedParameters,
                    reader => (
                        Database: (string?)batch.Database,
                        Schema: reader.GetString("schema_name"),
                        ObjectName: reader.GetString("object_name"),
                        ColumnName: reader.GetString("column_name")),
                    cancellationToken);
            }, cancellationToken);
        if (suggestions is not null)
        {
            return suggestions;
        }

        var unscopedParameters = new List<SqlParameter>(invalidColumns.Length);
        var matchPredicates = new List<string>(invalidColumns.Length);
        for (var i = 0; i < invalidColumns.Length; i++)
        {
            var paramName = $"@requested{i}";
            var value = invalidColumns[i];
            unscopedParameters.Add(new SqlParameter(paramName, SqlDbType.NVarChar, 128)
            {
                Value = value.Length <= 128 ? value : value[..128]
            });
            matchPredicates.Add($"CHARINDEX({paramName}, C.name) > 0 OR CHARINDEX(C.name, {paramName}) > 0");
        }

        var columnSql = $"""
                         SELECT TOP (5000)
                             schema_name=S.name,
                             object_name=O.name,
                             column_name=C.name
                         FROM sys.columns C
                         INNER JOIN sys.objects O ON O.object_id=C.object_id
                         INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                         WHERE O.is_ms_shipped=0 AND O.type IN (N'U', N'V')
                         ORDER BY
                             CASE WHEN {string.Join(" OR ", matchPredicates)} THEN 0 ELSE 1 END,
                             ABS(LEN(C.name) - LEN(@requested0)),
                             S.name, O.name, C.column_id;
                         """;
        var rows = await QueryAsync(
            columnSql,
            unscopedParameters,
            reader => (
                Database: (string?)currentDatabase,
                Schema: reader.GetString("schema_name"),
                ObjectName: reader.GetString("object_name"),
                ColumnName: reader.GetString("column_name")),
            cancellationToken);
        return RankColumnSuggestions(invalidColumns, rows, currentDatabase: currentDatabase);
    }

    internal static (string Sql, List<SqlParameter> Parameters) BuildReferencedObjectColumnsQuery(
        IReadOnlyList<(string? Schema, string Name)> referencedObjects)
    {
        var parameters = new List<SqlParameter>(referencedObjects.Count * 2);
        var predicates = new List<string>(referencedObjects.Count);
        var idx = 0;

        foreach (var obj in referencedObjects.Take(MaxReferencedObjectsForErrorSuggestions))
        {
            var objParam = $"@refObj{idx}";
            parameters.Add(new SqlParameter(objParam, SqlDbType.NVarChar, 128)
            {
                Value = obj.Name.Length <= 128 ? obj.Name : obj.Name[..128]
            });

            if (!string.IsNullOrWhiteSpace(obj.Schema))
            {
                var schemaParam = $"@refSchema{idx}";
                parameters.Add(new SqlParameter(schemaParam, SqlDbType.NVarChar, 128)
                {
                    Value = obj.Schema.Length <= 128 ? obj.Schema : obj.Schema[..128]
                });
                predicates.Add($"(S.name = {schemaParam} AND O.name = {objParam})");
            }
            else
            {
                predicates.Add($"(O.name = {objParam})");
            }

            idx++;
        }

        var filterClause = string.Join(" OR ", predicates);
        var sql = $"""
                   SELECT
                       schema_name=S.name,
                       object_name=O.name,
                       column_name=C.name
                   FROM sys.columns C
                   INNER JOIN sys.objects O ON O.object_id=C.object_id
                   INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                   WHERE O.is_ms_shipped=0
                       AND O.type IN (N'U', N'V')
                       AND ({filterClause})
                   ORDER BY S.name, O.name, C.column_id;
                   """;
        return (sql, parameters);
    }

    internal async Task<TableStructure> ReadTableStructureAsync(
        string schema, string name, CancellationToken cancellationToken)
    {
        var resolution = await GetStructureObjectAsync(schema, name, cancellationToken);
        var id = resolution.Object.ObjectId;
        var rows = await LoadColumnsAsync(id, cancellationToken);
        return new TableStructure(resolution, rows,
            () => GetIndexesCoreAsync(id, cancellationToken),
            () => GetConstraintsCoreAsync(id, cancellationToken),
            () => GetForeignKeysCoreAsync(id, cancellationToken),
            () => GetTriggersCoreAsync(id, cancellationToken));
    }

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
        return QueryAsync(
            sql,
            [
                new("@limit", SqlDbType.Int) { Value = queryLimit },
                new("@offset", SqlDbType.Int) { Value = offset },
                new("@column", SqlDbType.NVarChar, 256) { Value = parameterValue }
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
        var metadataRows = await QueryAsync(
            metadataSql,
            [
                new("@objectId", SqlDbType.Int) { Value = objectId },
                new("@column", SqlDbType.NVarChar, 128) { Value = column }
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
            ? new[] { new SqlParameter("@declaredMaxCharacters", SqlDbType.Int) { Value = declaredMaxCharacters.Value } }
            : [];
        return (await QueryAsync(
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
        return QueryAsync<object>(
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
        return QueryAsync<object>(
            sampleSql,
            [
                new("@sampleLimit", SqlDbType.Int) { Value = effectiveSampleLimit },
                new("@maxTextLength", SqlDbType.Int) { Value = _options.Limits.MaxTextLength }
            ],
            reader => new
            {
                value = reader.GetNullableString("sample_value"),
                length = reader.GetNullableInt32("value_length")
            },
            cancellationToken);
    }

    public async Task<object> GetIndexesAsync(string schema, string name, CancellationToken cancellationToken)
    {
        var resolution = await GetStructureObjectAsync(schema, name, cancellationToken);
        var dbObject = resolution.Object;
        return new
        {
            schema = dbObject.Schema,
            name = dbObject.Name,
            resolution = BuildResolutionInfo(resolution),
            indexes = await GetIndexesCoreAsync(dbObject.ObjectId, cancellationToken)
        };
    }

    public async Task<object> GetConstraintsAsync(string schema, string name, CancellationToken cancellationToken)
    {
        var resolution = await GetStructureObjectAsync(schema, name, cancellationToken);
        var dbObject = resolution.Object;
        return new
        {
            schema = dbObject.Schema,
            name = dbObject.Name,
            resolution = BuildResolutionInfo(resolution),
            constraints = await GetConstraintsCoreAsync(dbObject.ObjectId, cancellationToken)
        };
    }

    public async Task<object> GetForeignKeysAsync(string schema, string name, CancellationToken cancellationToken)
    {
        var resolution = await GetStructureObjectAsync(schema, name, cancellationToken);
        var dbObject = resolution.Object;
        return new
        {
            schema = dbObject.Schema,
            name = dbObject.Name,
            resolution = BuildResolutionInfo(resolution),
            foreignKeys = await GetForeignKeysCoreAsync(dbObject.ObjectId, cancellationToken)
        };
    }

    internal Task<List<T>> ReadModuleMatchesAsync<T>(
        IReadOnlyList<string> terms, string[] objectTypeCodes, int offset, int queryLimit,
        Func<UsageModuleSource, T> project, CancellationToken cancellationToken)
    {
        var parameters = new List<SqlParameter>
        {
            new("@limit", SqlDbType.Int) { Value = queryLimit },
            new("@offset", SqlDbType.Int) { Value = offset }
        };

        var termPredicates = new List<string>();
        for (var i = 0; i < terms.Count; i++)
        {
            var parameterName = $"@term{i}";
            parameters.Add(new SqlParameter(parameterName, SqlDbType.NVarChar, 4000) { Value = terms[i] });
            termPredicates.Add($"CHARINDEX({parameterName}, M.definition) > 0");
        }

        var typePredicates = BuildInPredicate("O.type", "type", objectTypeCodes, parameters);
        var sql = $"""
                   SELECT
                       schema_name=S.name,
                       object_name=O.name,
                       object_type=O.type,
                       object_type_desc=O.type_desc,
                       definition=M.definition,
                       modify_date=O.modify_date
                   FROM sys.sql_modules M
                   INNER JOIN sys.objects O ON O.object_id=M.object_id
                   INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                   WHERE O.is_ms_shipped=0
                       AND {typePredicates}
                       AND ({string.Join(" OR ", termPredicates)})
                   ORDER BY S.name, O.type, O.name
                   OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY;
                   """;

        return QueryAsync(
            sql,
            parameters,
            reader => project(new UsageModuleSource(
                reader.GetString("schema_name"),
                reader.GetString("object_name"),
                ObjectTypeMapper.ToPublicType(reader.GetString("object_type")),
                reader.GetString("object_type_desc"),
                reader.GetNullableString("definition") ?? string.Empty,
                reader.GetDateTime("modify_date"))),
            cancellationToken);
    }

    internal int ModuleMaxRows => _options.Limits.MaxRows;

    internal async Task<ValidationObject[]> LoadValidationObjectsAsync(
        IReadOnlyList<TsqlObjectReference> references,
        CancellationToken cancellationToken)
    {
        if (references.Count == 0)
        {
            return [];
        }

        var parameters = new List<SqlParameter>();
        var predicates = new List<string>();
        for (var i = 0; i < references.Count; i++)
        {
            parameters.Add(new($"@validationSchema{i}", SqlDbType.NVarChar, 128) { Value = references[i].Schema });
            parameters.Add(new($"@validationName{i}", SqlDbType.NVarChar, 128) { Value = references[i].Name });
            predicates.Add($"(S.name=@validationSchema{i} AND O.name=@validationName{i})");
        }

        var sql = $"""
                   SELECT
                       schema_name=S.name,
                       object_name=O.name,
                       object_type=O.type,
                       column_name=C.name
                   FROM sys.all_objects O
                   INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                   LEFT JOIN sys.all_columns C ON C.object_id=O.object_id
                   WHERE ({string.Join(" OR ", predicates)})
                   ORDER BY S.name, O.name, C.column_id;
                   """;
        var rows = await QueryAsync(
            sql,
            parameters,
            reader => new
            {
                Schema = reader.GetString("schema_name"),
                Name = reader.GetString("object_name"),
                Type = reader.GetString("object_type").Trim(),
                Column = reader.GetNullableString("column_name")
            },
            cancellationToken);
        return rows
            .GroupBy(row => BuildTargetKey(row.Schema, row.Name), StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var first = group.First();
                return new ValidationObject(
                    first.Schema,
                    first.Name,
                    first.Type,
                    group.Select(row => row.Column)
                        .Where(column => !string.IsNullOrWhiteSpace(column))
                        .Select(column => column!)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase));
            })
            .ToArray();
    }

    internal async Task<IReadOnlyDictionary<string, bool>> LoadValidationTypesAsync(
        IReadOnlyList<TsqlUserTypeReference> uniqueTypes,
        CancellationToken cancellationToken)
    {
        var parameters = new List<SqlParameter>();
        var predicates = new List<string>();
        for (var i = 0; i < uniqueTypes.Count; i++)
        {
            parameters.Add(new($"@typeSchema{i}", SqlDbType.NVarChar, 128) { Value = uniqueTypes[i].Schema });
            parameters.Add(new($"@typeName{i}", SqlDbType.NVarChar, 128) { Value = uniqueTypes[i].Name });
            predicates.Add($"(S.name=@typeSchema{i} AND T.name=@typeName{i})");
        }

        var sql = $"""
                   SELECT schema_name=S.name, type_name=T.name, is_table_type=T.is_table_type
                   FROM sys.types T
                   INNER JOIN sys.schemas S ON S.schema_id=T.schema_id
                   WHERE {string.Join(" OR ", predicates)};
                   """;
        var rows = await QueryAsync(
            sql,
            parameters,
            reader => new
            {
                Schema = reader.GetString("schema_name"),
                Name = reader.GetString("type_name"),
                IsTableType = reader.GetBoolean("is_table_type")
            },
            cancellationToken);
        return rows.ToDictionary(
            row => BuildTargetKey(row.Schema, row.Name),
            row => row.IsTableType,
            StringComparer.OrdinalIgnoreCase);
    }

    internal async Task<ValidationTarget> GetValidationTargetAsync(
        TsqlModuleTarget module,
        CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               object_type=O.type,
                               parameter_name=P.name,
                               type_schema=TS.name,
                               type_name=T.name
                           FROM sys.objects O
                           INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                           LEFT JOIN sys.parameters P ON P.object_id=O.object_id AND P.parameter_id>0
                           LEFT JOIN sys.types T ON T.user_type_id=P.user_type_id
                           LEFT JOIN sys.schemas TS ON TS.schema_id=T.schema_id
                           WHERE S.name=@schema AND O.name=@name
                           ORDER BY P.parameter_id;
                           """;
        var rows = await QueryAsync(
            sql,
            [
                new("@schema", SqlDbType.NVarChar, 128) { Value = module.Schema },
                new("@name", SqlDbType.NVarChar, 128) { Value = module.Name }
            ],
            reader => new
            {
                Type = reader.GetString("object_type").Trim(),
                ParameterName = reader.GetNullableString("parameter_name"),
                TypeSchema = reader.GetNullableString("type_schema"),
                TypeName = reader.GetNullableString("type_name")
            },
            cancellationToken);
        return new ValidationTarget(
            module.Schema,
            module.Name,
            module.Type,
            rows.Count > 0,
            rows
                .Where(row => !string.IsNullOrWhiteSpace(row.ParameterName))
                .Select(row => new ValidationParameter(
                    row.ParameterName!,
                    string.IsNullOrWhiteSpace(row.TypeSchema)
                    || row.TypeSchema.Equals("sys", StringComparison.OrdinalIgnoreCase)
                        ? row.TypeName ?? string.Empty
                        : $"{row.TypeSchema}.{row.TypeName}"))
                .ToArray());
    }

    internal string ComparisonDatabase => _connectionFactory.CurrentDatabase;

    internal (string Database, string Schema, string Name) ResolveComparisonTarget(string? schema, string name)
        => _options.ResolveQualifiedObject(ComparisonDatabase, schema, name);

    internal static bool IsMetadataPermissionError(Exception error)
        => error is SqlException { Number: 229 or 230 or 297 or 300 };

    internal int ResolveCommandTimeoutSeconds(int? requested)
    {
        var limits = _options.Limits;
        if (requested < 1 || requested > limits.MaxCommandTimeoutSeconds)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid,
                $"timeoutSeconds must be between 1 and {limits.MaxCommandTimeoutSeconds}.",
                hint: "Omit timeoutSeconds to use the configured command timeout.");
        }

        return requested ?? limits.CommandTimeoutSeconds;
    }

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
        var resultLimitBytes = _options.Limits.MaxResultMb * 1024L * 1024L;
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
                    $"Estimated payload exceeded {_options.Limits.MaxResultMb} MB.",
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

    internal async Task<DbObjectInfo> GetObjectAsync(
        string schema,
        string name,
        string[] typeCodes,
        CancellationToken cancellationToken)
    {
        var parameters = new List<SqlParameter>
        {
            new("@schema", SqlDbType.NVarChar, 128) { Value = schema },
            new("@name", SqlDbType.NVarChar, 128) { Value = name }
        };

        var typePredicates = BuildInPredicate("O.type", "type", typeCodes, parameters);
        var sql = $"""
                   SELECT TOP 1
                       object_id=O.object_id,
                       schema_name=S.name,
                       object_name=O.name,
                       object_type=O.type,
                       object_type_desc=O.type_desc,
                       create_date=O.create_date,
                       modify_date=O.modify_date,
                       description=CONVERT(NVARCHAR(4000), EP.value)
                   FROM sys.objects O
                   INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                   LEFT JOIN sys.extended_properties EP ON EP.class=1
                       AND EP.major_id=O.object_id
                       AND EP.minor_id=0
                       AND EP.name=N'MS_Description'
                   WHERE S.name=@schema
                       AND O.name=@name
                       AND {typePredicates};
                   """;

        var rows = await QueryAsync(
            sql,
            parameters,
            reader => new DbObjectInfo(
                reader.GetInt32("object_id"),
                reader.GetString("schema_name"),
                reader.GetString("object_name"),
                reader.GetString("object_type").Trim(),
                reader.GetString("object_type_desc"),
                reader.GetDateTime("create_date"),
                reader.GetDateTime("modify_date"),
                reader.GetNullableString("description")),
            cancellationToken);

        return rows.SingleOrDefault()
            ?? throw new SqlMcpException(ErrorCodes.ObjectNotFound, $"Object '{schema}.{name}' was not found.");
    }

    internal async Task<StructureObjectResolution> GetStructureObjectAsync(
        string schema,
        string name,
        CancellationToken cancellationToken)
    {
        var mappedName = MapStructureObjectName(name);
        if (mappedName is null)
        {
            return new StructureObjectResolution(
                await GetObjectAsync(schema, name, ["U", "V"], cancellationToken),
                schema,
                name,
                null,
                false,
                false);
        }

        try
        {
            return new StructureObjectResolution(
                await GetObjectAsync(schema, mappedName, ["U", "V"], cancellationToken),
                schema,
                name,
                mappedName,
                true,
                false);
        }
        catch (SqlMcpException ex) when (ex.ErrorCode == ErrorCodes.ObjectNotFound)
        {
            return new StructureObjectResolution(
                await GetObjectAsync(schema, name, ["U", "V"], cancellationToken),
                schema,
                name,
                mappedName,
                false,
                true);
        }
    }

    internal async Task<object?> GetStorageSummaryAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               row_count=SUM(PS.row_count),
                               reserved_mb=CONVERT(decimal(18,2), SUM(AU.total_pages) * 8.0 / 1024.0),
                               used_mb=CONVERT(decimal(18,2), SUM(AU.used_pages) * 8.0 / 1024.0),
                               data_mb=CONVERT(decimal(18,2), SUM(AU.data_pages) * 8.0 / 1024.0)
                           FROM sys.dm_db_partition_stats PS
                           LEFT JOIN sys.allocation_units AU ON AU.container_id=PS.partition_id
                           WHERE PS.object_id=@objectId
                               AND PS.index_id IN (0, 1);
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new
            {
                rowCount = reader.IsDBNull(reader.GetOrdinal("row_count")) ? 0L : Convert.ToInt64(reader.GetValue(reader.GetOrdinal("row_count"))),
                reservedMb = reader.IsDBNull(reader.GetOrdinal("reserved_mb")) ? 0m : reader.GetDecimal(reader.GetOrdinal("reserved_mb")),
                usedMb = reader.IsDBNull(reader.GetOrdinal("used_mb")) ? 0m : reader.GetDecimal(reader.GetOrdinal("used_mb")),
                dataMb = reader.IsDBNull(reader.GetOrdinal("data_mb")) ? 0m : reader.GetDecimal(reader.GetOrdinal("data_mb"))
            },
            cancellationToken);

        return rows.SingleOrDefault();
    }

    internal Task<DependencyEdge[]> LoadDependencyEdgesAsync(CancellationToken cancellationToken) =>
        MetadataCache.GetDependenciesAsync(_connectionFactory.CurrentDatabase, LoadAllDependencyEdgesAsync, cancellationToken);

    private async Task<DependencyEdge[]> LoadAllDependencyEdgesAsync(CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT DISTINCT
                               from_object_id=F.object_id,
                               from_schema=FS.name,
                               from_name=F.name,
                               from_type=F.type,
                               to_object_id=T.object_id,
                               to_schema=TS.name,
                               to_name=T.name,
                               to_type=T.type
                           FROM sys.sql_expression_dependencies D
                           INNER JOIN sys.objects F ON F.object_id=D.referencing_id
                           INNER JOIN sys.schemas FS ON FS.schema_id=F.schema_id
                           INNER JOIN sys.objects T ON T.object_id=D.referenced_id
                           INNER JOIN sys.schemas TS ON TS.schema_id=T.schema_id
                           WHERE F.is_ms_shipped=0
                               AND T.is_ms_shipped=0
                           ORDER BY FS.name, F.name, TS.name, T.name;
                           """;
        var rows = await QueryAsync(
            sql,
            [],
            reader => new DependencyEdge(
                reader.GetInt32("from_object_id"),
                reader.GetString("from_schema"),
                reader.GetString("from_name"),
                reader.GetString("from_type").Trim(),
                reader.GetInt32("to_object_id"),
                reader.GetString("to_schema"),
                reader.GetString("to_name"),
                reader.GetString("to_type").Trim()),
            cancellationToken);
        return rows.ToArray();
    }

    internal async Task<DependencyEdge[]> LoadDependencyEdgesForObjectAsync(
        int objectId,
        bool incoming,
        CancellationToken cancellationToken)
    {
        if (MetadataCache.GetFreshDependencies(_connectionFactory.CurrentDatabase) is { } edges)
        {
            return edges
                .Where(edge => incoming
                    ? edge.ToObjectId == objectId
                    : edge.FromObjectId == objectId)
                .ToArray();
        }

        var predicate = incoming
            ? "D.referenced_id=@objectId"
            : "D.referencing_id=@objectId";
        var sql = $"""
                   SELECT DISTINCT
                       from_object_id=F.object_id,
                       from_schema=FS.name,
                       from_name=F.name,
                       from_type=F.type,
                       to_object_id=T.object_id,
                       to_schema=TS.name,
                       to_name=T.name,
                       to_type=T.type
                   FROM sys.sql_expression_dependencies D
                   INNER JOIN sys.objects F ON F.object_id=D.referencing_id
                   INNER JOIN sys.schemas FS ON FS.schema_id=F.schema_id
                   INNER JOIN sys.objects T ON T.object_id=D.referenced_id
                   INNER JOIN sys.schemas TS ON TS.schema_id=T.schema_id
                   WHERE F.is_ms_shipped=0
                       AND T.is_ms_shipped=0
                       AND {predicate}
                   ORDER BY FS.name, F.name, TS.name, T.name;
                   """;
        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new DependencyEdge(
                reader.GetInt32("from_object_id"),
                reader.GetString("from_schema"),
                reader.GetString("from_name"),
                reader.GetString("from_type").Trim(),
                reader.GetInt32("to_object_id"),
                reader.GetString("to_schema"),
                reader.GetString("to_name"),
                reader.GetString("to_type").Trim()),
            cancellationToken);
        return rows.ToArray();
    }

    internal async Task<object[]> GetOutgoingDependenciesAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               referenced_server_name=D.referenced_server_name,
                               referenced_database_name=D.referenced_database_name,
                               referenced_schema_name=COALESCE(S.name, D.referenced_schema_name),
                               referenced_entity_name=COALESCE(O.name, D.referenced_entity_name),
                               referenced_minor_name=C.name,
                               referenced_type=O.type,
                               referenced_type_desc=O.type_desc,
                               referenced_class_desc=D.referenced_class_desc,
                               is_caller_dependent=D.is_caller_dependent,
                               is_ambiguous=D.is_ambiguous
                           FROM sys.sql_expression_dependencies D
                           LEFT JOIN sys.objects O ON O.object_id=D.referenced_id
                           LEFT JOIN sys.schemas S ON S.schema_id=O.schema_id
                           LEFT JOIN sys.columns C ON C.object_id=D.referenced_id
                               AND C.column_id=D.referenced_minor_id
                           WHERE D.referencing_id=@objectId
                           ORDER BY referenced_schema_name, referenced_entity_name, referenced_minor_name;
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new
            {
                referencedServer = reader.GetNullableString("referenced_server_name"),
                referencedDatabase = reader.GetNullableString("referenced_database_name"),
                referencedSchema = reader.GetNullableString("referenced_schema_name"),
                referencedName = reader.GetNullableString("referenced_entity_name"),
                referencedColumn = reader.GetNullableString("referenced_minor_name"),
                referencedType = ObjectTypeMapper.ToPublicType(reader.GetNullableString("referenced_type") ?? string.Empty),
                referencedTypeDesc = reader.GetNullableString("referenced_type_desc"),
                referencedClassDesc = reader.GetNullableString("referenced_class_desc"),
                isCallerDependent = reader.GetBoolean("is_caller_dependent"),
                isAmbiguous = reader.GetBoolean("is_ambiguous")
            },
            cancellationToken);

        return rows.Cast<object>().ToArray();
    }

    internal async Task<object[]> GetIncomingDependenciesAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               referencing_schema_name=S.name,
                               referencing_entity_name=O.name,
                               referencing_type=O.type,
                               referencing_type_desc=O.type_desc,
                               referenced_minor_name=C.name,
                               is_caller_dependent=D.is_caller_dependent,
                               is_ambiguous=D.is_ambiguous
                           FROM sys.sql_expression_dependencies D
                           INNER JOIN sys.objects O ON O.object_id=D.referencing_id
                           INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                           LEFT JOIN sys.columns C ON C.object_id=D.referenced_id
                               AND C.column_id=D.referenced_minor_id
                           WHERE D.referenced_id=@objectId
                           ORDER BY S.name, O.name, D.referenced_minor_id;
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new
            {
                referencingSchema = reader.GetString("referencing_schema_name"),
                referencingName = reader.GetString("referencing_entity_name"),
                referencingType = ObjectTypeMapper.ToPublicType(reader.GetString("referencing_type")),
                referencingTypeDesc = reader.GetString("referencing_type_desc"),
                referencedColumn = reader.GetNullableString("referenced_minor_name"),
                isCallerDependent = reader.GetBoolean("is_caller_dependent"),
                isAmbiguous = reader.GetBoolean("is_ambiguous")
            },
            cancellationToken);

        return rows.Cast<object>().ToArray();
    }

    internal async Task<UsageMatch[]> FindUsageColumnMatchesAsync(
        string name,
        string? schema,
        CancellationToken cancellationToken)
    {
        var sql = $"""
                   SELECT
                       schema_name=S.name,
                       object_name=O.name,
                       object_type=O.type,
                       object_type_desc=O.type_desc,
                       column_name=C.name,
                       column_id=C.column_id
                   FROM sys.columns C
                   INNER JOIN sys.objects O ON O.object_id=C.object_id
                   INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                   WHERE O.type IN (N'U', N'V')
                       AND O.is_ms_shipped=0
                       AND C.name=@name
                       {(string.IsNullOrWhiteSpace(schema) ? string.Empty : "AND S.name=@schema")}
                   ORDER BY S.name, O.name, C.column_id;
                   """;

        var parameters = new List<SqlParameter>
        {
            new("@name", SqlDbType.NVarChar, 128) { Value = name }
        };

        if (!string.IsNullOrWhiteSpace(schema))
        {
            parameters.Add(new("@schema", SqlDbType.NVarChar, 128) { Value = schema });
        }

        var rows = await QueryAsync(
            sql,
            parameters,
            reader => new UsageMatch(
                "column",
                reader.GetString("schema_name"),
                reader.GetString("object_name"),
                ObjectTypeMapper.ToPublicType(reader.GetString("object_type")),
                reader.GetString("object_type_desc"),
                "exact_column",
                reader.GetString("column_name"),
                null,
                null,
                $"Column ordinal {reader.GetInt32("column_id")}.",
                1.0,
                reader.GetInt32("column_id")),
            cancellationToken);

        return rows.ToArray();
    }

    internal Task<UsageModuleSource[]> LoadModuleCatalogAsync(CancellationToken cancellationToken) =>
        MetadataCache.GetModulesAsync(_connectionFactory.CurrentDatabase, LoadAllModuleSourcesAsync,
            LoadModuleCatalogVersionsAsync, cancellationToken);

    private async Task<Dictionary<int, DateTime>> LoadModuleCatalogVersionsAsync(
        CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT object_id=O.object_id, modify_date=O.modify_date
                           FROM sys.sql_modules M
                           INNER JOIN sys.objects O ON O.object_id=M.object_id
                           WHERE O.is_ms_shipped=0
                               AND O.type IN (N'V', N'P', N'PC', N'FN', N'IF', N'TF', N'FS', N'FT', N'TR');
                           """;
        var rows = await QueryAsync(
            sql,
            [],
            reader => new
            {
                ObjectId = reader.GetInt32("object_id"),
                ModifyDate = reader.GetDateTime("modify_date")
            },
            cancellationToken);
        return rows.ToDictionary(row => row.ObjectId, row => row.ModifyDate);
    }

    private async Task<UsageModuleSource[]> LoadAllModuleSourcesAsync(CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               object_id=O.object_id,
                               schema_name=S.name,
                               object_name=O.name,
                               object_type=O.type,
                               object_type_desc=O.type_desc,
                               definition=M.definition,
                               modify_date=O.modify_date
                           FROM sys.sql_modules M
                           INNER JOIN sys.objects O ON O.object_id=M.object_id
                           INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                           WHERE O.is_ms_shipped=0
                               AND O.type IN (N'V', N'P', N'PC', N'FN', N'IF', N'TF', N'FS', N'FT', N'TR')
                           ORDER BY S.name, O.type, O.name;
                           """;
        var rows = await QueryAsync(
            sql,
            [],
            reader =>
            {
                var definition = reader.GetNullableString("definition") ?? string.Empty;
                var typeCode = reader.GetString("object_type").Trim();
                return new UsageModuleSource(
                    reader.GetString("schema_name"),
                    reader.GetString("object_name"),
                    ObjectTypeMapper.ToPublicType(typeCode),
                    reader.GetString("object_type_desc"),
                    definition,
                    reader.GetDateTime("modify_date"),
                    reader.GetInt32("object_id"),
                    typeCode,
                    BuildLineStartOffsets(definition));
            },
            cancellationToken);
        return rows.ToArray();
    }

    // The same catalog may exist on several replicas. Bind both cursor formats to the route.
    internal string CursorDatabase => _options.Policy is null
        ? _connectionFactory.CurrentDatabase
        : $"{_options.ConnectionName}\n{_options.Server}\n{_connectionFactory.CurrentDatabase}";

    private Core.SearchPaging Paging => new(CursorDatabase, JsonResponse.Options);
    internal string EncodeCursor(int offset, string fingerprint) => Paging.EncodeCursor(offset, fingerprint);
    internal int DecodeCursor(string? cursor, string fingerprint) => Paging.DecodeCursor(cursor, fingerprint);

    internal async Task<TableSchemaModel?> TryLoadTableSchemaModelAsync(
        string schema, string name, CancellationToken cancellationToken)
    {
        try
        {
            return await LoadTableSchemaModelAsync(schema, name, cancellationToken);
        }
        catch (SqlMcpException ex) when (ex.ErrorCode == ErrorCodes.ObjectNotFound)
        {
            // A missing table is a comparison outcome. Other failures must propagate.
            return null;
        }
    }

    private async Task<TableSchemaModel> LoadTableSchemaModelAsync(
        string schema,
        string name,
        CancellationToken cancellationToken)
    {
        var dbObject = await GetObjectAsync(schema, name, ["U"], cancellationToken);
        const string columnSql = """
                                 SELECT
                                     column_id=C.column_id,
                                     column_name=C.name,
                                     type_schema=SCHEMA_NAME(T.schema_id),
                                     type_name=T.name,
                                     is_user_defined=T.is_user_defined,
                                     max_length=C.max_length,
                                     precision=C.precision,
                                     scale=C.scale,
                                     is_nullable=C.is_nullable,
                                     is_identity=CONVERT(bit, CASE WHEN IC.column_id IS NULL THEN 0 ELSE 1 END),
                                     is_computed=C.is_computed,
                                     computed_definition=CC.definition,
                                     default_constraint_name=DC.name,
                                     default_definition=DC.definition,
                                     description=CONVERT(NVARCHAR(4000), EP.value)
                                 FROM sys.columns C
                                 INNER JOIN sys.types T ON T.user_type_id=C.user_type_id
                                 LEFT JOIN sys.identity_columns IC ON IC.object_id=C.object_id AND IC.column_id=C.column_id
                                 LEFT JOIN sys.computed_columns CC ON CC.object_id=C.object_id AND CC.column_id=C.column_id
                                 LEFT JOIN sys.default_constraints DC ON DC.parent_object_id=C.object_id AND DC.parent_column_id=C.column_id
                                 LEFT JOIN sys.extended_properties EP ON EP.class=1
                                     AND EP.major_id=C.object_id
                                     AND EP.minor_id=C.column_id
                                     AND EP.name=N'MS_Description'
                                 WHERE C.object_id=@objectId
                                 ORDER BY C.column_id;
                                 """;
        var columns = await QueryAsync(
            columnSql,
            [new("@objectId", SqlDbType.Int) { Value = dbObject.ObjectId }],
            reader => new TableColumnSpec(
                reader.GetInt32("column_id"),
                reader.GetString("column_name"),
                TableScriptAnalyzer.BuildDatabaseTypeSignature(
                    reader.GetString("type_schema"),
                    reader.GetString("type_name"),
                    reader.GetBoolean("is_user_defined"),
                    reader.GetInt16("max_length"),
                    reader.GetByte("precision"),
                    reader.GetByte("scale")),
                reader.GetBoolean("is_nullable"),
                reader.GetBoolean("is_identity"),
                reader.GetBoolean("is_computed"),
                TableScriptAnalyzer.NormalizeExpression(reader.GetNullableString("computed_definition")),
                reader.GetNullableString("default_constraint_name"),
                TableScriptAnalyzer.NormalizeExpression(reader.GetNullableString("default_definition")),
                reader.GetNullableString("description")),
            cancellationToken);

        const string indexSql = """
                                SELECT
                                    index_id=I.index_id,
                                    index_name=I.name,
                                    type_desc=I.type_desc,
                                    is_unique=I.is_unique,
                                    is_primary_key=I.is_primary_key,
                                    filter_definition=I.filter_definition,
                                    key_ordinal=IC.key_ordinal,
                                    index_column_id=IC.index_column_id,
                                    is_included_column=IC.is_included_column,
                                    is_descending_key=IC.is_descending_key,
                                    column_name=C.name
                                FROM sys.indexes I
                                LEFT JOIN sys.index_columns IC ON IC.object_id=I.object_id AND IC.index_id=I.index_id
                                LEFT JOIN sys.columns C ON C.object_id=IC.object_id AND C.column_id=IC.column_id
                                WHERE I.object_id=@objectId AND I.index_id>0 AND I.is_hypothetical=0
                                ORDER BY I.index_id, IC.key_ordinal, IC.index_column_id;
                                """;
        var indexRows = await QueryAsync(
            indexSql,
            [new("@objectId", SqlDbType.Int) { Value = dbObject.ObjectId }],
            reader => new IndexRow(
                reader.GetInt32("index_id"),
                reader.GetNullableString("index_name"),
                reader.GetString("type_desc"),
                reader.GetBoolean("is_unique"),
                reader.GetBoolean("is_primary_key"),
                !string.IsNullOrWhiteSpace(reader.GetNullableString("filter_definition")),
                reader.GetNullableString("filter_definition"),
                reader.GetByte("key_ordinal"),
                reader.GetInt32("index_column_id"),
                reader.GetBoolean("is_included_column"),
                reader.GetBoolean("is_descending_key"),
                reader.GetNullableString("column_name")),
            cancellationToken);
        var indexes = indexRows
            .GroupBy(row => row.IndexId)
            .Select(group =>
            {
                var first = group.First();
                return new TableIndexSpec(
                    first.IndexName,
                    first.TypeDesc.StartsWith("CLUSTERED", StringComparison.OrdinalIgnoreCase) ? "CLUSTERED" : "NONCLUSTERED",
                    first.IsUnique,
                    first.IsPrimaryKey,
                    group.Where(row => !row.IsIncludedColumn && row.KeyOrdinal > 0 && row.ColumnName is not null)
                        .OrderBy(row => row.KeyOrdinal)
                        .Select(row => new TableKeyColumnSpec(row.ColumnName!, row.IsDescendingKey))
                        .ToArray(),
                    group.Where(row => row.IsIncludedColumn && row.ColumnName is not null)
                        .OrderBy(row => row.IndexColumnId)
                        .Select(row => row.ColumnName!)
                        .ToArray(),
                    TableScriptAnalyzer.NormalizeExpression(first.FilterDefinition));
            })
            .ToArray();

        const string keySql = """
                              SELECT
                                  constraint_name=KC.name,
                                  constraint_type=KC.type,
                                  column_name=C.name,
                                  key_ordinal=IC.key_ordinal,
                                  is_descending_key=IC.is_descending_key
                              FROM sys.key_constraints KC
                              INNER JOIN sys.index_columns IC ON IC.object_id=KC.parent_object_id AND IC.index_id=KC.unique_index_id AND IC.key_ordinal>0
                              INNER JOIN sys.columns C ON C.object_id=IC.object_id AND C.column_id=IC.column_id
                              WHERE KC.parent_object_id=@objectId
                              ORDER BY KC.name, IC.key_ordinal;
                              """;
        var keyRows = await QueryAsync(
            keySql,
            [new("@objectId", SqlDbType.Int) { Value = dbObject.ObjectId }],
            reader => new
            {
                Name = reader.GetString("constraint_name"),
                Type = reader.GetString("constraint_type").Trim() == "PK" ? "PRIMARY_KEY" : "UNIQUE",
                Column = reader.GetString("column_name"),
                Ordinal = reader.GetByte("key_ordinal"),
                Descending = reader.GetBoolean("is_descending_key")
            },
            cancellationToken);
        var keys = keyRows.GroupBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new TableKeyConstraintSpec(
                group.Key,
                group.First().Type,
                group.OrderBy(row => row.Ordinal).Select(row => new TableKeyColumnSpec(row.Column, row.Descending)).ToArray()))
            .ToArray();

        var defaults = columns
            .Where(column => !string.IsNullOrWhiteSpace(column.DefaultDefinition))
            .Select(column => new TableDefaultConstraintSpec(
                column.DefaultConstraintName,
                column.Name,
                column.DefaultDefinition!))
            .ToArray();
        const string checkSql = """
                                SELECT constraint_name=name, definition
                                FROM sys.check_constraints
                                WHERE parent_object_id=@objectId
                                ORDER BY name;
                                """;
        var checks = await QueryAsync(
            checkSql,
            [new("@objectId", SqlDbType.Int) { Value = dbObject.ObjectId }],
            reader => new TableCheckConstraintSpec(
                reader.GetString("constraint_name"),
                TableScriptAnalyzer.NormalizeExpression(reader.GetNullableString("definition"))),
            cancellationToken);

        const string foreignKeySql = """
                                     SELECT
                                         foreign_key_name=FK.name,
                                         parent_column=PC.name,
                                         referenced_schema=RS.name,
                                         referenced_table=RT.name,
                                         referenced_column=RC.name,
                                         constraint_column_id=FKC.constraint_column_id,
                                         delete_action=FK.delete_referential_action_desc,
                                         update_action=FK.update_referential_action_desc
                                     FROM sys.foreign_keys FK
                                     INNER JOIN sys.foreign_key_columns FKC ON FKC.constraint_object_id=FK.object_id
                                     INNER JOIN sys.columns PC ON PC.object_id=FKC.parent_object_id AND PC.column_id=FKC.parent_column_id
                                     INNER JOIN sys.tables RT ON RT.object_id=FK.referenced_object_id
                                     INNER JOIN sys.schemas RS ON RS.schema_id=RT.schema_id
                                     INNER JOIN sys.columns RC ON RC.object_id=FKC.referenced_object_id AND RC.column_id=FKC.referenced_column_id
                                     WHERE FK.parent_object_id=@objectId
                                     ORDER BY FK.name, FKC.constraint_column_id;
                                     """;
        var foreignKeyRows = await QueryAsync(
            foreignKeySql,
            [new("@objectId", SqlDbType.Int) { Value = dbObject.ObjectId }],
            reader => new
            {
                Name = reader.GetString("foreign_key_name"),
                ParentColumn = reader.GetString("parent_column"),
                ReferencedSchema = reader.GetString("referenced_schema"),
                ReferencedTable = reader.GetString("referenced_table"),
                ReferencedColumn = reader.GetString("referenced_column"),
                Ordinal = reader.GetInt32("constraint_column_id"),
                DeleteAction = reader.GetString("delete_action"),
                UpdateAction = reader.GetString("update_action")
            },
            cancellationToken);
        var foreignKeys = foreignKeyRows.GroupBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new TableForeignKeySpec(
                group.Key,
                group.OrderBy(row => row.Ordinal).Select(row => row.ParentColumn).ToArray(),
                group.First().ReferencedSchema,
                group.First().ReferencedTable,
                group.OrderBy(row => row.Ordinal).Select(row => row.ReferencedColumn).ToArray(),
                group.First().DeleteAction,
                group.First().UpdateAction))
            .ToArray();

        return new TableSchemaModel(
            dbObject.Schema,
            dbObject.Name,
            columns.ToArray(),
            indexes,
            keys,
            defaults,
            checks.ToArray(),
            foreignKeys,
            dbObject.Description);
    }

    internal async Task<object[]> GetColumnsAsync(int objectId, CancellationToken cancellationToken)
    {
        var rows = await LoadColumnsAsync(objectId, cancellationToken);
        return FormatStructuredColumns(rows, true, true);
    }

    private async Task<List<ColumnInfo>> LoadColumnsAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               column_id=C.column_id,
                               column_name=C.name,
                               data_type=T.name,
                               max_length=C.max_length,
                               precision=C.precision,
                               scale=C.scale,
                               is_nullable=C.is_nullable,
                               is_identity=CONVERT(bit, CASE WHEN IC.column_id IS NULL THEN 0 ELSE 1 END),
                               is_computed=C.is_computed,
                               computed_definition=CC.definition,
                               default_constraint_name=DC.name,
                               default_definition=DC.definition,
                               description=CONVERT(NVARCHAR(4000), EP.value)
                           FROM sys.columns C
                           INNER JOIN sys.types T ON T.user_type_id=C.user_type_id
                           LEFT JOIN sys.identity_columns IC ON IC.object_id=C.object_id
                               AND IC.column_id=C.column_id
                           LEFT JOIN sys.computed_columns CC ON CC.object_id=C.object_id
                               AND CC.column_id=C.column_id
                           LEFT JOIN sys.default_constraints DC ON DC.parent_object_id=C.object_id
                               AND DC.parent_column_id=C.column_id
                           LEFT JOIN sys.extended_properties EP ON EP.class=1
                               AND EP.major_id=C.object_id
                               AND EP.minor_id=C.column_id
                               AND EP.name=N'MS_Description'
                           WHERE C.object_id=@objectId
                           ORDER BY C.column_id;
                           """;

        return await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new ColumnInfo(
                reader.GetInt32("column_id"),
                reader.GetString("column_name"),
                reader.GetString("data_type"),
                NormalizeMaxLengthBytes(reader.GetInt16("max_length")),
                NormalizeMaxLengthCharacters(reader.GetInt16("max_length"), reader.GetString("data_type")),
                reader.GetByte("precision"),
                reader.GetByte("scale"),
                reader.GetBoolean("is_nullable"),
                reader.GetBoolean("is_identity"),
                reader.GetBoolean("is_computed"),
                reader.GetNullableString("computed_definition"),
                reader.GetNullableString("default_constraint_name"),
                reader.GetNullableString("default_definition"),
                reader.GetNullableString("description")),
            cancellationToken);
    }

    internal async Task<object[]> GetIndexesCoreAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               index_id=I.index_id,
                               index_name=I.name,
                               type_desc=I.type_desc,
                               is_unique=I.is_unique,
                               is_primary_key=I.is_primary_key,
                               has_filter=I.has_filter,
                               filter_definition=I.filter_definition,
                               key_ordinal=IC.key_ordinal,
                               index_column_id=IC.index_column_id,
                               is_included_column=IC.is_included_column,
                               is_descending_key=IC.is_descending_key,
                               column_name=C.name
                           FROM sys.indexes I
                           LEFT JOIN sys.index_columns IC ON IC.object_id=I.object_id
                               AND IC.index_id=I.index_id
                           LEFT JOIN sys.columns C ON C.object_id=IC.object_id
                               AND C.column_id=IC.column_id
                           WHERE I.object_id=@objectId
                               AND I.index_id>0
                           ORDER BY I.index_id, IC.key_ordinal, IC.index_column_id;
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new IndexRow(
                reader.GetInt32("index_id"),
                reader.GetNullableString("index_name"),
                reader.GetString("type_desc"),
                reader.GetBoolean("is_unique"),
                reader.GetBoolean("is_primary_key"),
                reader.GetBoolean("has_filter"),
                reader.GetNullableString("filter_definition"),
                reader.GetByte("key_ordinal"),
                reader.GetInt32("index_column_id"),
                reader.GetBoolean("is_included_column"),
                reader.GetBoolean("is_descending_key"),
                reader.GetNullableString("column_name")),
            cancellationToken);

        return rows
            .GroupBy(row => row.IndexId)
            .Select(group =>
            {
                var first = group.First();
                return new
                {
                    name = first.IndexName,
                    type = first.TypeDesc,
                    isUnique = first.IsUnique,
                    isPrimaryKey = first.IsPrimaryKey,
                    keyColumns = group
                        .Where(row => !row.IsIncludedColumn && row.KeyOrdinal > 0 && row.ColumnName is not null)
                        .OrderBy(row => row.KeyOrdinal)
                        .Select(row => new { name = row.ColumnName, descending = row.IsDescendingKey })
                        .ToArray(),
                    includedColumns = group
                        .Where(row => row.IsIncludedColumn && row.ColumnName is not null)
                        .OrderBy(row => row.IndexColumnId)
                        .Select(row => row.ColumnName)
                        .ToArray(),
                    filterDefinition = first.HasFilter ? first.FilterDefinition : null
                };
            })
            .Cast<object>()
            .ToArray();
    }

    internal async Task<object> GetConstraintsCoreAsync(int objectId, CancellationToken cancellationToken)
    {
        var keyConstraints = await GetKeyConstraintsAsync(objectId, cancellationToken);
        var defaultConstraints = await GetDefaultConstraintsAsync(objectId, cancellationToken);
        var checkConstraints = await GetCheckConstraintsAsync(objectId, cancellationToken);

        return new
        {
            keyConstraints,
            defaultConstraints,
            checkConstraints
        };
    }

    private async Task<object[]> GetKeyConstraintsAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               constraint_name=KC.name,
                               constraint_type=KC.type,
                               constraint_type_desc=KC.type_desc,
                               column_name=C.name,
                               key_ordinal=IC.key_ordinal,
                               is_descending_key=IC.is_descending_key
                           FROM sys.key_constraints KC
                           INNER JOIN sys.index_columns IC ON IC.object_id=KC.parent_object_id
                               AND IC.index_id=KC.unique_index_id
                               AND IC.key_ordinal>0
                           INNER JOIN sys.columns C ON C.object_id=IC.object_id
                               AND C.column_id=IC.column_id
                           WHERE KC.parent_object_id=@objectId
                           ORDER BY KC.name, IC.key_ordinal;
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new
            {
                Name = reader.GetString("constraint_name"),
                Type = reader.GetString("constraint_type"),
                TypeDesc = reader.GetString("constraint_type_desc"),
                ColumnName = reader.GetString("column_name"),
                KeyOrdinal = reader.GetByte("key_ordinal"),
                Descending = reader.GetBoolean("is_descending_key")
            },
            cancellationToken);

        return rows
            .GroupBy(row => row.Name)
            .Select(group =>
            {
                var first = group.First();
                return new
                {
                    name = first.Name,
                    type = first.Type,
                    typeDesc = first.TypeDesc,
                    columns = group.OrderBy(row => row.KeyOrdinal)
                        .Select(row => new { name = row.ColumnName, descending = row.Descending })
                        .ToArray()
                };
            })
            .Cast<object>()
            .ToArray();
    }

    private async Task<object[]> GetDefaultConstraintsAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               constraint_name=DC.name,
                               column_name=C.name,
                               definition=DC.definition
                           FROM sys.default_constraints DC
                           INNER JOIN sys.columns C ON C.object_id=DC.parent_object_id
                               AND C.column_id=DC.parent_column_id
                           WHERE DC.parent_object_id=@objectId
                           ORDER BY C.column_id;
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new
            {
                name = reader.GetString("constraint_name"),
                column = reader.GetString("column_name"),
                definition = reader.GetNullableString("definition")
            },
            cancellationToken);

        return rows.Cast<object>().ToArray();
    }

    private async Task<object[]> GetCheckConstraintsAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               constraint_name=CC.name,
                               definition=CC.definition,
                               is_disabled=CC.is_disabled,
                               is_not_trusted=CC.is_not_trusted
                           FROM sys.check_constraints CC
                           WHERE CC.parent_object_id=@objectId
                           ORDER BY CC.name;
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new
            {
                name = reader.GetString("constraint_name"),
                definition = reader.GetNullableString("definition"),
                isDisabled = reader.GetBoolean("is_disabled"),
                isNotTrusted = reader.GetBoolean("is_not_trusted")
            },
            cancellationToken);

        return rows.Cast<object>().ToArray();
    }

    internal async Task<object[]> GetTriggersCoreAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               trigger_id=T.object_id,
                               trigger_name=T.name,
                               event_name=E.type_desc,
                               is_disabled=T.is_disabled,
                               is_instead_of_trigger=T.is_instead_of_trigger,
                               create_date=T.create_date,
                               modify_date=T.modify_date
                           FROM sys.triggers T
                           LEFT JOIN sys.trigger_events E ON E.object_id=T.object_id
                           WHERE T.parent_id=@objectId
                               AND T.is_ms_shipped=0
                           ORDER BY T.name, E.type_desc;
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new TriggerEventRow(
                reader.GetInt32("trigger_id"),
                reader.GetString("trigger_name"),
                reader.GetNullableString("event_name"),
                reader.GetBoolean("is_disabled"),
                reader.GetBoolean("is_instead_of_trigger"),
                reader.GetDateTime("create_date"),
                reader.GetDateTime("modify_date")),
            cancellationToken);

        return GroupTriggerEvents(rows);
    }

    internal async Task<object[]> GetForeignKeysCoreAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               foreign_key_name=FK.name,
                               parent_schema=PS.name,
                               parent_table=PT.name,
                               parent_column=PC.name,
                               referenced_schema=RS.name,
                               referenced_table=RT.name,
                               referenced_column=RC.name,
                               constraint_column_id=FKC.constraint_column_id,
                               delete_action=FK.delete_referential_action_desc,
                               update_action=FK.update_referential_action_desc,
                               is_disabled=FK.is_disabled,
                               is_not_trusted=FK.is_not_trusted,
                               direction=CASE WHEN FK.parent_object_id=@objectId THEN N'outgoing' ELSE N'incoming' END
                           FROM sys.foreign_keys FK
                           INNER JOIN sys.foreign_key_columns FKC ON FKC.constraint_object_id=FK.object_id
                           INNER JOIN sys.tables PT ON PT.object_id=FK.parent_object_id
                           INNER JOIN sys.schemas PS ON PS.schema_id=PT.schema_id
                           INNER JOIN sys.columns PC ON PC.object_id=FKC.parent_object_id
                               AND PC.column_id=FKC.parent_column_id
                           INNER JOIN sys.tables RT ON RT.object_id=FK.referenced_object_id
                           INNER JOIN sys.schemas RS ON RS.schema_id=RT.schema_id
                           INNER JOIN sys.columns RC ON RC.object_id=FKC.referenced_object_id
                               AND RC.column_id=FKC.referenced_column_id
                           WHERE FK.parent_object_id=@objectId
                               OR FK.referenced_object_id=@objectId
                           ORDER BY FK.name, FKC.constraint_column_id;
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new ForeignKeyRow(
                reader.GetString("foreign_key_name"),
                reader.GetString("parent_schema"),
                reader.GetString("parent_table"),
                reader.GetString("parent_column"),
                reader.GetString("referenced_schema"),
                reader.GetString("referenced_table"),
                reader.GetString("referenced_column"),
                reader.GetInt32("constraint_column_id"),
                reader.GetString("delete_action"),
                reader.GetString("update_action"),
                reader.GetBoolean("is_disabled"),
                reader.GetBoolean("is_not_trusted"),
                reader.GetString("direction")),
            cancellationToken);

        return rows
            .GroupBy(row => row.Name)
            .Select(group =>
            {
                var first = group.First();
                return new
                {
                    name = first.Name,
                    direction = first.Direction,
                    parentTable = new { schema = first.ParentSchema, name = first.ParentTable },
                    parentColumns = group.OrderBy(row => row.Ordinal).Select(row => row.ParentColumn).ToArray(),
                    referencedTable = new { schema = first.ReferencedSchema, name = first.ReferencedTable },
                    referencedColumns = group.OrderBy(row => row.Ordinal).Select(row => row.ReferencedColumn).ToArray(),
                    deleteAction = first.DeleteAction,
                    updateAction = first.UpdateAction,
                    isDisabled = first.IsDisabled,
                    isNotTrusted = first.IsNotTrusted
                };
            })
            .Cast<object>()
            .ToArray();
    }

    private async Task<List<T>> QueryAsync<T>(
        string sql,
        IEnumerable<SqlParameter> parameters,
        Func<SqlDataReader, T> map,
        CancellationToken cancellationToken,
        int? commandTimeoutSeconds = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
    {
        try
        {
            await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
            await using var session = sessionContext is null ? null
                : new ReadonlySession(connection, commandTimeoutSeconds ?? _options.Limits.CommandTimeoutSeconds);
            if (session is not null)
            {
                await session.StartAsync(sessionContext, cancellationToken);
            }

            await using var command = CreateCommand(connection, sql, commandTimeoutSeconds);
            command.Transaction = session?.Transaction;
            foreach (var parameter in parameters)
            {
                command.Parameters.Add(parameter);
            }

            var rows = new List<T>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(map(reader));
            }

            return rows;
        }
        catch (SqlMcpException)
        {
            throw;
        }
        catch (SqlException ex) when (ex.Number == -2)
        {
            throw new SqlMcpException(ErrorCodes.SqlTimeout, "SQL command timed out.", ex.Message,
                Core.SqlErrorCatalog.BuildSqlErrorHint(ErrorCodes.SqlTimeout), ex, ex.Number, ex.LineNumber,
                Core.SqlErrorCatalog.BuildSqlErrorSuggestions(ErrorCodes.SqlTimeout, _options.Limits.MaxCommandTimeoutSeconds));
        }
        catch (SqlException ex) when (ex.Number == 1222)
        {
            throw new SqlMcpException(ErrorCodes.SqlLockTimeout, "SQL lock timeout.", ex.Message, null, ex);
        }
        catch (SqlException ex)
        {
            var errorCode = Core.SqlErrorCatalog.ClassifySqlError(ex.Number);
            throw new SqlMcpException(
                errorCode,
                ex.Message,
                ex.Message,
                null,
                ex,
                ex.Number,
                ex.LineNumber);
        }
    }

    internal SqlCommand CreateCommand(SqlConnection connection, string sql, int? commandTimeoutSeconds = null)
    {
        return new SqlCommand(sql, connection)
        {
            CommandTimeout = commandTimeoutSeconds ?? _options.Limits.CommandTimeoutSeconds
        };
    }

    private static SqlParameter CreateSqlParameter(UserSqlParameterSpec spec)
    {
        var parameter = new SqlParameter(spec.Name, spec.DbType)
        {
            Value = spec.Value ?? DBNull.Value
        };

        if (spec.Size is not null)
        {
            parameter.Size = spec.Size.Value;
        }

        if (spec.DbType == SqlDbType.Decimal)
        {
            parameter.Precision = 38;
            parameter.Scale = 10;
        }

        return parameter;
    }

    internal async Task<ModuleDefinitionInfo> GetModuleDefinitionCoreAsync(
        string schema,
        string name,
        CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT TOP 1
                               schema_name=S.name,
                               object_name=O.name,
                               object_type=O.type,
                               object_type_desc=O.type_desc,
                               create_date=O.create_date,
                               modify_date=O.modify_date,
                               has_view_definition=HAS_PERMS_BY_NAME(
                                   QUOTENAME(S.name) + N'.' + QUOTENAME(O.name),
                                   N'OBJECT',
                                   N'VIEW DEFINITION'),
                               is_encrypted=CONVERT(INT, OBJECTPROPERTYEX(O.object_id, N'IsEncrypted')),
                               definition=OBJECT_DEFINITION(O.object_id)
                           FROM sys.objects O
                           INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                           WHERE S.name=@schema
                               AND O.name=@name
                               AND O.type IN (N'V', N'P', N'PC', N'FN', N'IF', N'TF', N'TR');
                           """;

        var rows = await QueryAsync(
            sql,
            [
                new("@schema", SqlDbType.NVarChar, 128) { Value = schema },
                new("@name", SqlDbType.NVarChar, 128) { Value = name }
            ],
            reader => new ModuleDefinitionInfo(
                reader.GetString("schema_name"),
                reader.GetString("object_name"),
                ObjectTypeMapper.ToPublicType(reader.GetString("object_type")),
                reader.GetString("object_type_desc"),
                reader.GetDateTime("create_date"),
                reader.GetDateTime("modify_date"),
                ReadNullablePermission(reader.GetNullableInt32("has_view_definition")),
                ReadNullablePermission(reader.GetNullableInt32("is_encrypted")),
                reader.GetNullableString("definition") ?? string.Empty),
            cancellationToken);

        var module = rows.SingleOrDefault();
        if (module is null)
        {
            throw new SqlMcpException(ErrorCodes.ObjectNotFound, $"Module '{schema}.{name}' was not found.");
        }

        if (string.IsNullOrWhiteSpace(module.Definition))
        {
            throw BuildModuleDefinitionUnavailableException(
                module.Schema,
                module.Name,
                module.HasViewDefinition,
                module.IsEncrypted);
        }

        return module;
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
        if (text.Length <= _options.Limits.MaxTextLength)
        {
            return text;
        }

        truncation.TextValuesTruncated++;
        truncation.ColumnsWithTruncatedText.Add(columnName);
        return QueryResultShape.TruncateText(text, _options.Limits.MaxTextLength);
    }

    internal void EnsureQueryResultBudget(object result, string? hint = null)
    {
        // Reserve room for the final elapsed-time/timestamp context, which is added after this check.
        var measured = MeasureResponse(result, _options,
            _connectionFactory.CachedUserName, database: _connectionFactory.CurrentDatabase);
        new Core.ResponseBudget(_options.Limits.MaxResultMb).EnsureFits(measured, reserveBytes: 256, hint: hint);
    }

    private static long? GetNullableInt64(SqlDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal)
            ? null
            : Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    private static decimal? GetNullableDecimal(SqlDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal)
            ? null
            : Convert.ToDecimal(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    private static string BuildLikeAny(string expression, int termCount)
    {
        return string.Join(" OR ", Enumerable.Range(0, termCount).Select(i => $"{expression} LIKE @term{i}"));
    }

    private static string BuildInPredicate(
        string expression,
        string parameterPrefix,
        IReadOnlyList<string> values,
        List<SqlParameter> parameters)
    {
        if (values.Count == 0)
        {
            return "1=0";
        }

        var parameterNames = new List<string>();
        for (var i = 0; i < values.Count; i++)
        {
            var parameterName = $"@{parameterPrefix}{i}";
            parameterNames.Add(parameterName);
            parameters.Add(new SqlParameter(parameterName, SqlDbType.NVarChar, 2) { Value = values[i] });
        }

        return $"{expression} IN ({string.Join(", ", parameterNames)})";
    }

    internal async Task<object> ValidateTextSearchTargetsAsync(bool hasViewDefinition, CancellationToken cancellationToken)
    {
        if (!hasViewDefinition || _options.Policy?.Has(SqlPermission.ViewDefinition) == false)
            return new { skipped = true, checkedTargetCount = 0, reason = "VIEW DEFINITION is required for column validation." };

        var enabledTargets = _options.TextSearch.Targets
            .Where(target => target.Enabled)
            .ToArray();

        if (enabledTargets.Length == 0)
        {
            return new
            {
                ok = true,
                checkedTargetCount = 0,
                invalidTargetCount = 0,
                targets = Array.Empty<object>()
            };
        }

        var validNameTargets = enabledTargets
            .Where(target => IsValidTextSearchTarget(target))
            .ToArray();
        var columnLookup = await LoadTextSearchTargetColumnsAsync(LowCodeReader, validNameTargets, cancellationToken);

        var targetResults = enabledTargets
            .Select(target => BuildTextSearchTargetValidation(target, columnLookup))
            .ToArray();

        return new
        {
            ok = targetResults.All(target => target.Ok),
            checkedTargetCount = targetResults.Length,
            invalidTargetCount = targetResults.Count(target => !target.Ok),
            targets = targetResults.Select(target => new
            {
                target.Profile,
                target.Schema,
                target.Table,
                target.TextColumn,
                target.Ok,
                target.TableExists,
                target.IdentifierConfigOk,
                target.ConfiguredColumns,
                target.MissingColumns,
                target.Hint
            }).ToArray()
        };
    }

    internal LowCodeTarget LowCodeTarget => new(_options.ConnectionName, _connectionFactory.CurrentDatabase,
        Paging, _options.TextSearch, _options.Limits, _options.Policy);
    internal ILowCodeReader LowCodeReader { get; }
}

internal static class SqlDataReaderExtensions
{
    public static string GetString(this SqlDataReader reader, string name)
    {
        return reader.GetString(reader.GetOrdinal(name));
    }

    public static string? GetNullableString(this SqlDataReader reader, string name)
        => GetNullableString((DbDataReader)reader, name);

    internal static string? GetNullableString(this DbDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : Convert.ToString(reader.GetValue(ordinal));
    }

    public static int GetInt32(this SqlDataReader reader, string name)
    {
        return reader.GetInt32(reader.GetOrdinal(name));
    }

    public static int? GetNullableInt32(this SqlDataReader reader, string name)
        => GetNullableInt32((DbDataReader)reader, name);

    internal static int? GetNullableInt32(this DbDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : Convert.ToInt32(reader.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
    }

    public static short GetInt16(this SqlDataReader reader, string name)
    {
        return reader.GetInt16(reader.GetOrdinal(name));
    }

    public static byte GetByte(this SqlDataReader reader, string name)
    {
        return reader.GetByte(reader.GetOrdinal(name));
    }

    public static bool GetBoolean(this SqlDataReader reader, string name)
    {
        return reader.GetBoolean(reader.GetOrdinal(name));
    }

    public static bool GetBooleanFromInt(this SqlDataReader reader, string name)
    {
        return Convert.ToInt32(reader.GetValue(reader.GetOrdinal(name)), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    public static DateTime GetDateTime(this SqlDataReader reader, string name)
    {
        return reader.GetDateTime(reader.GetOrdinal(name));
    }
}
