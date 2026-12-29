using System.Data;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using static SqlServerMcp.Sql.ColumnSuggestions;
using static SqlServerMcp.Sql.ErrorReferences;
using static SqlServerMcp.Sql.MetadataPatterns;

namespace SqlServerMcp.Features.Metadata;

internal sealed class SqlErrorSuggestions(SqlQueryReader sqlReader, CompiledTarget boundTarget,
    ObjectCatalogReader objectReader)
{
    public async Task<IReadOnlyList<string>> GetSqlErrorSuggestionsAsync(
        int sqlErrorNumber,
        string message,
        string? sql,
        CancellationToken cancellationToken,
        int? lineNumber = null)
    {
        if (sqlErrorNumber == 208)
        {
            if (!boundTarget.Policy.Has(SqlPermission.ViewDefinition)) return [];
            var quotedReference = QuotedReferenceRegex.Match(message);
            if (!quotedReference.Success)
            {
                return [];
            }

            var resolved = await objectReader.ReadObjectCandidatesAsync(quotedReference.Groups["value"].Value, null, null, 5, cancellationToken);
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

        var currentDatabase = boundTarget.Database;
        var suggestions = await GetReferencedColumnSuggestionsAsync(invalidColumns, sql, lineNumber, boundTarget,
            async objects =>
            {
                var (scopedSql, scopedParameters) = BuildReferencedObjectColumnsQuery(objects);
                return await sqlReader.QueryAsync(
                    scopedSql,
                    scopedParameters,
                    reader => (
                        Database: (string?)currentDatabase,
                        Schema: reader.GetString("schema_name"),
                        ObjectName: reader.GetString("object_name"),
                        ColumnName: reader.GetString("column_name")),
                    cancellationToken);
            }, cancellationToken);
        if (suggestions is not null)
        {
            return suggestions;
        }

        var unscopedParameters = new List<QueryArgument>(invalidColumns.Length);
        var matchPredicates = new List<string>(invalidColumns.Length);
        for (var i = 0; i < invalidColumns.Length; i++)
        {
            var paramName = $"@requested{i}";
            var value = invalidColumns[i];
            unscopedParameters.Add(new QueryArgument(paramName, SqlDbType.NVarChar, value.Length <= 128 ? value : value[..128], 128));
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
        var rows = await sqlReader.QueryAsync(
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

    internal static (string Sql, List<QueryArgument> Parameters) BuildReferencedObjectColumnsQuery(
        IReadOnlyList<(string? Schema, string Name)> referencedObjects)
    {
        var parameters = new List<QueryArgument>(referencedObjects.Count * 2);
        var predicates = new List<string>(referencedObjects.Count);
        var idx = 0;

        foreach (var obj in referencedObjects.Take(MaxReferencedObjectsForErrorSuggestions))
        {
            var objParam = $"@refObj{idx}";
            parameters.Add(new QueryArgument(objParam, SqlDbType.NVarChar, obj.Name.Length <= 128 ? obj.Name : obj.Name[..128], 128));

            if (!string.IsNullOrWhiteSpace(obj.Schema))
            {
                var schemaParam = $"@refSchema{idx}";
                parameters.Add(new QueryArgument(schemaParam, SqlDbType.NVarChar, obj.Schema.Length <= 128 ? obj.Schema : obj.Schema[..128], 128));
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
}
