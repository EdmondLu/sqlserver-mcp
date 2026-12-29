namespace SqlServerMcp.Sql;

internal static class TsqlColumnDiagnostics
{
    public static IEnumerable<TsqlValidationDiagnostic> FindLocalTableColumnErrors(
        IEnumerable<TsqlColumnReference> columnReferences)
    {
        foreach (var reference in columnReferences.Where(reference => reference.Identifiers.Length >= 2))
        {
            if (reference.Binding is not
                {
                    Kind: "temporary_table" or "table_variable" or "cte" or "derived_table",
                    Columns.Count: > 0
                } binding)
            {
                continue;
            }

            var column = reference.Identifiers[^1];
            if (!binding.Columns.Contains(column))
            {
                yield return new TsqlValidationDiagnostic(
                    "unresolved_column",
                    "error",
                    $"{binding.Kind switch
                    {
                        "temporary_table" => "Temporary table",
                        "table_variable" => "Table variable",
                        "cte" => "CTE",
                        _ => "Derived table"
                    }} '{binding.Name}' has no column '{column}'.",
                    reference.Line,
                    reference.Column,
                    column,
                    $"Available columns: {string.Join(", ", binding.Columns.OrderBy(value => value))}");
            }
        }
    }

    public static IEnumerable<TsqlValidationDiagnostic> FindInconclusiveColumnWarnings(
        IEnumerable<TsqlColumnReference> columnReferences)
    {
        var references = columnReferences
            .Where(reference => !string.IsNullOrWhiteSpace(reference.InconclusiveReason))
            .ToArray();
        if (references.Length == 0)
        {
            return [];
        }

        var first = references.OrderBy(reference => reference.Line).ThenBy(reference => reference.Column).First();
        var aliases = references
            .Where(reference => reference.Identifiers.Length >= 2)
            .Select(reference => reference.Identifiers[^2])
            .Where(alias => !string.IsNullOrWhiteSpace(alias))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(alias => alias, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var scopeCount = references
            .Select(reference => reference.ScopeStartOffset)
            .Where(offset => offset is not null)
            .Distinct()
            .Count();
        var referenceText = aliases.Length == 0
            ? null
            : string.Join(", ", aliases.Take(10)) + (aliases.Length > 10 ? ", ..." : string.Empty);
        return
        [
            new TsqlValidationDiagnostic(
                "analysis_inconclusive",
                "warning",
                $"Static analysis could not conclusively bind {references.Length} column reference{(references.Length == 1 ? string.Empty : "s")} across {aliases.Length} alias{(aliases.Length == 1 ? string.Empty : "es")} and {scopeCount} query scope{(scopeCount == 1 ? string.Empty : "s")}.",
                first.Line,
                first.Column,
                referenceText,
                "These references were not treated as unresolved; inspect the first location when derived, CTE, or APPLY projections must be verified manually.")
        ];
    }
}
