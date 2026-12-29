using System.Data;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Sql;
using static SqlServerMcp.Sql.UsageSearch;

namespace SqlServerMcp.Features.Metadata;

internal sealed class DependencyReader(SqlQueryReader sqlReader,
    IMetadataCache<UsageModuleSource, DependencyEdge> cache)
{
    internal Task<DependencyEdge[]> LoadDependencyEdgesAsync(CancellationToken cancellationToken) =>
        cache.GetDependenciesAsync(LoadAllDependencyEdgesAsync, cancellationToken);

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
        var rows = await sqlReader.QueryAsync(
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
        if (cache.GetFreshDependencies() is { } edges)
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
        var rows = await sqlReader.QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int, objectId)],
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

        var rows = await sqlReader.QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int, objectId)],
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

        var rows = await sqlReader.QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int, objectId)],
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

        var parameters = new List<QueryArgument>
        {
            new("@name", SqlDbType.NVarChar, name, 128)
        };

        if (!string.IsNullOrWhiteSpace(schema))
        {
            parameters.Add(new("@schema", SqlDbType.NVarChar, schema, 128));
        }

        var rows = await sqlReader.QueryAsync(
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
        cache.GetModulesAsync(LoadAllModuleSourcesAsync,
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
        var rows = await sqlReader.QueryAsync(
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
        var rows = await sqlReader.QueryAsync(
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
}
