using System.Data;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using static SqlServerMcp.Core.SearchPaging;
using static SqlServerMcp.Core.SqlText;
using static SqlServerMcp.Features.Metadata.CatalogPredicates;
using static SqlServerMcp.Sql.ObjectModels;
using static SqlServerMcp.Sql.ObjectNames;

namespace SqlServerMcp.Features.Metadata;

internal sealed class ObjectCatalogReader(SqlQueryReader sqlReader, CompiledTarget boundTarget)
{
    internal static (string Sql, List<QueryArgument> Parameters) BuildFindObjectsQuery(FindObjectsFilter filter)
    {
        var orderBy = filter.SortBy switch
        {
            "modify_date" => "modify_date DESC, schema_name, object_name",
            "name" => "schema_name, object_name",
            _ => "matched_object_name DESC, matched_schema_name DESC, matched_description DESC, object_name, schema_name"
        };

        var parameters = new List<QueryArgument>();
        var typePredicates = BuildInPredicate("O.type", "type", filter.ObjectTypeCodes, parameters);
        var dateFilter = string.Empty;
        if (filter.ModifiedSince is { } modifiedSince && filter.Since is { } since)
        {
            // sys.objects stores server-local time. Only convert inputs that specify an offset.
            if (modifiedSince.EndsWith('Z') || modifiedSince.AsSpan(10).ContainsAny('+', '-'))
            {
                parameters.Add(new("@modifiedSince", SqlDbType.DateTimeOffset, since));
                dateFilter = "AND O.modify_date >= CONVERT(datetime2, SWITCHOFFSET(@modifiedSince, DATEPART(TZOFFSET, SYSDATETIMEOFFSET())))";
            }
            else
            {
                parameters.Add(new("@modifiedSince", SqlDbType.DateTime2, since.DateTime));
                dateFilter = "AND O.modify_date >= @modifiedSince";
            }
        }

        var terms = SplitKeyword(filter.Keyword ?? string.Empty);
        for (var i = 0; i < terms.Count; i++)
        {
            parameters.Add(new($"@term{i}", SqlDbType.NVarChar, $"%{terms[i]}%", 4000));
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
        query.Parameters.Add(new("@offset", SqlDbType.Int, offset));
        query.Parameters.Add(new("@lastRank", SqlDbType.BigInt, (long)offset + effectiveLimit + 1));

        return sqlReader.QueryAsync(query.Sql, query.Parameters, reader => new ObjectMatchRow(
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
        var (_, requestedSchema, requestedName) = boundTarget.ResolveQualifiedObject(null, schema, name);
        if (!IsSafeIdentifier(requestedSchema) || !IsSafeIdentifier(requestedName))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Object reference contains an invalid identifier.",
                name);
        }

        var effectiveLimit = Math.Clamp(limit ?? 10, 1, 50);
        var typeCodes = ObjectTypeMapper.MapAllTypes(objectTypes);
        var parameters = new List<QueryArgument>();
        var typePredicate = BuildInPredicate("O.type", "resolveType", typeCodes, parameters);
        const int scanLimit = 20_000;
        parameters.Add(new("@scanLimit", SqlDbType.Int, scanLimit));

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

        var rows = await sqlReader.QueryAsync(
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

    internal async Task<DbObjectInfo> GetObjectAsync(
        string schema,
        string name,
        string[] typeCodes,
        CancellationToken cancellationToken)
    {
        var parameters = new List<QueryArgument>
        {
            new("@schema", SqlDbType.NVarChar, schema, 128),
            new("@name", SqlDbType.NVarChar, name, 128)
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

        var rows = await sqlReader.QueryAsync(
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

        var rows = await sqlReader.QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int, objectId)],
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
}
