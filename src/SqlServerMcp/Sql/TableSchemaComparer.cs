using static SqlServerMcp.Sql.TableSchemaNormalization;

namespace SqlServerMcp.Sql;

internal static class TableSchemaComparer
{
    public static TableStructureComparison Compare(
        TableSchemaModel expected,
        TableSchemaModel actual,
        bool includeDescriptions = false)
    {
        var differences = new List<TableStructureDifference>();
        CompareColumns(expected.Columns, actual.Columns, differences);
        CompareNamedSet("index", expected.Indexes, actual.Indexes, IndexKey, differences);
        CompareNamedSet("key_constraint", expected.KeyConstraints, actual.KeyConstraints, KeyConstraintKey, differences);
        CompareNamedSet("default_constraint", expected.DefaultConstraints, actual.DefaultConstraints, DefaultConstraintKey, differences);
        CompareNamedSet("check_constraint", expected.CheckConstraints, actual.CheckConstraints, CheckConstraintKey, differences);
        CompareNamedSet("foreign_key", expected.ForeignKeys, actual.ForeignKeys, ForeignKeyKey, differences);
        if (includeDescriptions)
        {
            CompareDescriptions(expected, actual, differences);
        }

        return new TableStructureComparison(differences.Count == 0, differences.ToArray());
    }

    private static void CompareColumns(
        TableColumnSpec[] expected,
        TableColumnSpec[] actual,
        ICollection<TableStructureDifference> differences)
    {
        var actualByName = new Dictionary<string, TableColumnSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in actual)
        {
            if (!actualByName.TryAdd(column.Name, column))
            {
                differences.Add(new("column", column.Name, "duplicate", null, column));
            }
        }

        foreach (var expectedColumn in expected)
        {
            if (!actualByName.Remove(expectedColumn.Name, out var actualColumn))
            {
                differences.Add(new("column", expectedColumn.Name, "missing", expectedColumn, null));
                continue;
            }

            var expectedComparable = expectedColumn with
            {
                DefaultConstraintName = NormalizeOptionalName(expectedColumn.DefaultConstraintName)
            };
            var actualComparable = actualColumn with
            {
                DefaultConstraintName = expectedColumn.DefaultConstraintName is null
                    ? null
                    : NormalizeOptionalName(actualColumn.DefaultConstraintName)
            };
            if (expectedComparable.Ordinal != actualComparable.Ordinal
                || (!expectedComparable.Computed
                    && !expectedComparable.TypeSignature.Equals(actualComparable.TypeSignature, StringComparison.OrdinalIgnoreCase))
                || (expectedComparable.Nullable is not null && expectedComparable.Nullable != actualComparable.Nullable)
                || expectedComparable.Identity != actualComparable.Identity
                || expectedComparable.Computed != actualComparable.Computed
                || NormalizeExpression(expectedComparable.ComputedDefinition) != NormalizeExpression(actualComparable.ComputedDefinition)
                || NormalizeExpression(expectedComparable.DefaultDefinition) != NormalizeExpression(actualComparable.DefaultDefinition)
                || !string.Equals(expectedComparable.DefaultConstraintName, actualComparable.DefaultConstraintName, StringComparison.OrdinalIgnoreCase))
            {
                differences.Add(new("column", expectedColumn.Name, "changed", expectedColumn, actualColumn));
            }
        }

        foreach (var unexpected in actualByName.Values.OrderBy(column => column.Ordinal))
        {
            differences.Add(new("column", unexpected.Name, "unexpected", null, unexpected));
        }
    }

    private static void CompareDescriptions(
        TableSchemaModel expected,
        TableSchemaModel actual,
        ICollection<TableStructureDifference> differences)
    {
        if (!string.Equals(
                NormalizeDescription(expected.Description),
                NormalizeDescription(actual.Description),
                StringComparison.Ordinal))
        {
            differences.Add(new(
                "table_description",
                $"{expected.Schema}.{expected.Name}",
                "changed",
                expected.Description,
                actual.Description));
        }

        var actualColumns = actual.Columns.ToLookup(column => column.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var expectedColumn in expected.Columns)
        {
            if (actualColumns[expectedColumn.Name].FirstOrDefault() is not { } actualColumn)
            {
                continue;
            }

            if (!string.Equals(
                    NormalizeDescription(expectedColumn.Description),
                    NormalizeDescription(actualColumn.Description),
                    StringComparison.Ordinal))
            {
                differences.Add(new(
                    "column_description",
                    expectedColumn.Name,
                    "changed",
                    expectedColumn.Description,
                    actualColumn.Description));
            }
        }
    }

    private static string NormalizeDescription(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : value.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();

    private static void CompareNamedSet<T>(
        string section,
        T[] expected,
        T[] actual,
        Func<T, string> semanticKey,
        ICollection<TableStructureDifference> differences)
        where T : INamedTableElement
    {
        var remaining = actual.ToList();
        foreach (var expectedItem in expected)
        {
            var expectedKey = semanticKey(expectedItem);
            var matchIndex = remaining.FindIndex(item => semanticKey(item).Equals(expectedKey, StringComparison.OrdinalIgnoreCase));
            if (matchIndex < 0)
            {
                differences.Add(new(section, expectedItem.Name ?? expectedKey, "missing_or_changed", expectedItem, null));
                continue;
            }

            var actualItem = remaining[matchIndex];
            remaining.RemoveAt(matchIndex);
            if (expectedItem.Name is not null
                && !expectedItem.Name.Equals(actualItem.Name, StringComparison.OrdinalIgnoreCase))
            {
                differences.Add(new(section, expectedItem.Name, "name_changed", expectedItem, actualItem));
            }
        }

        foreach (var unexpected in remaining)
        {
            differences.Add(new(section, unexpected.Name ?? semanticKey(unexpected), "unexpected", null, unexpected));
        }
    }

    private static string IndexKey(TableIndexSpec value) => string.Join(
        "|",
        value.Type.ToUpperInvariant(),
        value.Unique,
        value.PrimaryKey,
        string.Join(",", value.KeyColumns.Select(column => $"{column.Name.ToUpperInvariant()}:{column.Descending}")),
        string.Join(",", value.IncludedColumns.Select(column => column.ToUpperInvariant())),
        NormalizeExpression(value.FilterDefinition));

    private static string KeyConstraintKey(TableKeyConstraintSpec value) => string.Join(
        "|",
        value.Type.ToUpperInvariant(),
        string.Join(",", value.Columns.Select(column => $"{column.Name.ToUpperInvariant()}:{column.Descending}")));

    private static string DefaultConstraintKey(TableDefaultConstraintSpec value) =>
        $"{value.Column.ToUpperInvariant()}|{NormalizeExpression(value.Definition)}";

    private static string CheckConstraintKey(TableCheckConstraintSpec value) => NormalizeExpression(value.Definition);

    private static string ForeignKeyKey(TableForeignKeySpec value) => string.Join(
        "|",
        string.Join(",", value.ParentColumns.Select(column => column.ToUpperInvariant())),
        value.ReferencedSchema.ToUpperInvariant(),
        value.ReferencedTable.ToUpperInvariant(),
        string.Join(",", value.ReferencedColumns.Select(column => column.ToUpperInvariant())),
        value.DeleteAction.ToUpperInvariant(),
        value.UpdateAction.ToUpperInvariant());

    private static string? NormalizeOptionalName(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
