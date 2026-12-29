using System.Data;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using static SqlServerMcp.Features.Metadata.CatalogPredicates;
using static SqlServerMcp.Sql.ModuleOutline;

namespace SqlServerMcp.Features.Metadata;

internal sealed class ModuleReader(SqlQueryReader sqlReader) : IModuleReader
{
    internal Task<List<T>> ReadModuleMatchesAsync<T>(
        IReadOnlyList<string> terms, string[] objectTypeCodes, int offset, int queryLimit,
        Func<UsageModuleSource, T> project, CancellationToken cancellationToken)
    {
        var parameters = new List<QueryArgument>
        {
            new("@limit", SqlDbType.Int, queryLimit),
            new("@offset", SqlDbType.Int, offset)
        };

        var termPredicates = new List<string>();
        for (var i = 0; i < terms.Count; i++)
        {
            var parameterName = $"@term{i}";
            parameters.Add(new QueryArgument(parameterName, SqlDbType.NVarChar, terms[i], 4000));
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

        return sqlReader.QueryAsync(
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

    private static bool? ReadNullablePermission(int? value) => value switch
    {
        1 => true,
        0 => false,
        _ => null
    };

    public async Task<ModuleDefinitionInfo> ReadModuleAsync(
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

        var rows = await sqlReader.QueryAsync(
            sql,
            [
                new("@schema", SqlDbType.NVarChar, schema, 128),
                new("@name", SqlDbType.NVarChar, name, 128)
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
}
