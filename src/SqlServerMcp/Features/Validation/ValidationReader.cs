using System.Data;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Sql;
using static SqlServerMcp.Core.SqlText;

namespace SqlServerMcp.Features.Validation;

internal sealed class ValidationReader(SqlQueryReader sqlReader, CompiledTarget boundTarget)
{
    internal string CurrentDatabase => boundTarget.Database;

    internal async Task<ValidationObject[]> LoadValidationObjectsAsync(
        IReadOnlyList<TsqlObjectReference> references,
        CancellationToken cancellationToken)
    {
        if (references.Count == 0)
        {
            return [];
        }

        var parameters = new List<QueryArgument>();
        var predicates = new List<string>();
        for (var i = 0; i < references.Count; i++)
        {
            parameters.Add(new($"@validationSchema{i}", SqlDbType.NVarChar, references[i].Schema, 128));
            parameters.Add(new($"@validationName{i}", SqlDbType.NVarChar, references[i].Name, 128));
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
        var rows = await sqlReader.QueryAsync(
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
        var parameters = new List<QueryArgument>();
        var predicates = new List<string>();
        for (var i = 0; i < uniqueTypes.Count; i++)
        {
            parameters.Add(new($"@typeSchema{i}", SqlDbType.NVarChar, uniqueTypes[i].Schema, 128));
            parameters.Add(new($"@typeName{i}", SqlDbType.NVarChar, uniqueTypes[i].Name, 128));
            predicates.Add($"(S.name=@typeSchema{i} AND T.name=@typeName{i})");
        }

        var sql = $"""
                   SELECT schema_name=S.name, type_name=T.name, is_table_type=T.is_table_type
                   FROM sys.types T
                   INNER JOIN sys.schemas S ON S.schema_id=T.schema_id
                   WHERE {string.Join(" OR ", predicates)};
                   """;
        var rows = await sqlReader.QueryAsync(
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
        var rows = await sqlReader.QueryAsync(
            sql,
            [
                new("@schema", SqlDbType.NVarChar, module.Schema, 128),
                new("@name", SqlDbType.NVarChar, module.Name, 128)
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

    internal (string Database, string Schema, string Name) ResolveComparisonTarget(string? schema, string name)
        => boundTarget.ResolveQualifiedObject(CurrentDatabase, schema, name);
}
