using System.Data;
using SqlServerMcp.Configuration;
using SqlServerMcp.DataAccess;
using static SqlServerMcp.Core.SqlText;

namespace SqlServerMcp.Sql;

// Health checks and configuration searches inspect precisely the same configured columns.
internal static class TextSearchTargets
{
    internal static async Task<Dictionary<string, HashSet<string>>> LoadTextSearchTargetColumnsAsync(
        ILowCodeReader reader, IReadOnlyList<TextSearchTargetOptions> targets,
        CancellationToken cancellationToken)
    {
        if (targets.Count == 0)
        {
            return new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        }

        var parameters = new List<LowCodeParameter>();
        var predicates = new List<string>();
        for (var i = 0; i < targets.Count; i++)
        {
            var schemaParameter = $"@schema{i}";
            var tableParameter = $"@table{i}";
            parameters.Add(new LowCodeParameter(schemaParameter, SqlDbType.NVarChar, targets[i].Schema, 128));
            parameters.Add(new LowCodeParameter(tableParameter, SqlDbType.NVarChar, targets[i].Table, 128));
            predicates.Add($"(S.name={schemaParameter} AND O.name={tableParameter})");
        }

        var sql = $"""
                   SELECT
                       schema_name=S.name,
                       object_name=O.name,
                       column_name=C.name
                   FROM sys.objects O
                   INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                   INNER JOIN sys.columns C ON C.object_id=O.object_id
                   WHERE O.type IN (N'U', N'V')
                       AND ({string.Join(" OR ", predicates)})
                   ORDER BY S.name, O.name, C.column_id;
                   """;

        var rows = await reader.ReadAsync(
            sql,
            parameters,
            reader => new
            {
                Schema = reader.GetString(reader.GetOrdinal("schema_name")),
                Name = reader.GetString(reader.GetOrdinal("object_name")),
                Column = reader.GetString(reader.GetOrdinal("column_name"))
            },
            cancellationToken);

        var lookup = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in rows.GroupBy(row => BuildTargetKey(row.Schema, row.Name), StringComparer.OrdinalIgnoreCase))
        {
            lookup[group.Key] = group
                .Select(row => row.Column)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        return lookup;
    }

    internal static TextSearchTargetValidation BuildTextSearchTargetValidation(
        TextSearchTargetOptions target,
        IReadOnlyDictionary<string, HashSet<string>> columnLookup)
    {
        var identifierConfigOk = IsValidTextSearchTarget(target);
        var configuredColumns = GetConfiguredTextSearchColumns(target).ToArray();
        var targetKey = BuildTargetKey(target.Schema, target.Table);
        var tableExists = columnLookup.TryGetValue(targetKey, out var existingColumns);
        var missingColumns = identifierConfigOk && tableExists
            ? configuredColumns
                .Where(column => !existingColumns!.Contains(column))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : configuredColumns;
        var ok = identifierConfigOk && tableExists && missingColumns.Length == 0;

        var hint = ok
            ? null
            : !identifierConfigOk
                ? "Check textSearch target identifiers; only simple schema, table, and column names are allowed."
                : !tableExists
                    ? "Check that the configured table or view exists in the target database."
                    : "Check configured textSearch column names against the target table or view.";

        return new TextSearchTargetValidation(
            target.Profile,
            target.Schema,
            target.Table,
            target.TextColumn,
            ok,
            tableExists,
            identifierConfigOk,
            configuredColumns,
            missingColumns,
            hint);
    }

    internal static bool IsValidTextSearchTarget(TextSearchTargetOptions target)
    {
        return !string.IsNullOrWhiteSpace(target.Schema)
               && !string.IsNullOrWhiteSpace(target.Table)
               && !string.IsNullOrWhiteSpace(target.TextColumn)
               && IsSafeIdentifier(target.Schema)
               && IsSafeIdentifier(target.Table)
               && IsSafeIdentifier(target.TextColumn)
               && (string.IsNullOrWhiteSpace(target.KeyColumn) || IsSafeIdentifier(target.KeyColumn))
               && (string.IsNullOrWhiteSpace(target.NameColumn) || IsSafeIdentifier(target.NameColumn))
               && target.LabelColumns.All(IsSafeIdentifier)
               && (string.IsNullOrWhiteSpace(target.CreatedAtColumn) || IsSafeIdentifier(target.CreatedAtColumn))
               && (string.IsNullOrWhiteSpace(target.UpdatedAtColumn) || IsSafeIdentifier(target.UpdatedAtColumn))
               && (string.IsNullOrWhiteSpace(target.CreatedByColumn) || IsSafeIdentifier(target.CreatedByColumn))
               && (string.IsNullOrWhiteSpace(target.UpdatedByColumn) || IsSafeIdentifier(target.UpdatedByColumn))
               && (string.IsNullOrWhiteSpace(target.ContentKindColumn) || IsSafeIdentifier(target.ContentKindColumn));
    }

    private static IEnumerable<string> GetConfiguredTextSearchColumns(TextSearchTargetOptions target)
    {
        yield return target.TextColumn;
        foreach (var column in new[]
                 {
                     target.KeyColumn,
                     target.NameColumn,
                     target.CreatedAtColumn,
                     target.UpdatedAtColumn,
                     target.CreatedByColumn,
                     target.UpdatedByColumn,
                     target.ContentKindColumn
                 })
        {
            if (!string.IsNullOrWhiteSpace(column))
            {
                yield return column!;
            }
        }

        foreach (var column in target.LabelColumns)
        {
            yield return column;
        }
    }

    internal sealed record TextSearchTargetValidation(
        string Profile,
        string Schema,
        string Table,
        string TextColumn,
        bool Ok,
        bool TableExists,
        bool IdentifierConfigOk,
        string[] ConfiguredColumns,
        string[] MissingColumns,
        string? Hint);
}
