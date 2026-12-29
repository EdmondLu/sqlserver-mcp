using System.Data;
using SqlServerMcp.Infrastructure;
using static SqlServerMcp.Sql.ObjectNames;

namespace SqlServerMcp.Sql;

internal static class TableDescription
{
    internal static object BuildTableDescription(TableStructure structure, DescribeTablePreset preset,
        object[] columns, DescribeColumnSelection? columnSelection, object[]? indexes, object? constraints,
        object[]? foreignKeys, object[]? triggers)
    {
        var dbObject = structure.Resolution.Object;
        return new
        {
            schema = dbObject.Schema,
            name = dbObject.Name,
            type = ObjectTypeMapper.ToPublicType(dbObject.Type),
            typeDesc = dbObject.TypeDesc,
            description = preset.IncludeDescriptions ? dbObject.Description : null,
            resolution = BuildResolutionInfo(structure.Resolution),
            mode = preset.Mode,
            includes = new
            {
                indexes = preset.IncludeIndexes,
                constraints = preset.IncludeConstraints,
                foreignKeys = preset.IncludeForeignKeys,
                defaults = preset.IncludeDefaults,
                descriptions = preset.IncludeDescriptions,
                triggers = preset.IncludeTriggers
            },
            columnCount = columns.Length,
            totalColumnCount = columnSelection is null ? (int?)null : structure.Rows.Count,
            columnSelection,
            columns,
            indexes,
            constraints,
            foreignKeys,
            triggers
        };
    }

    internal static (object[] Columns, DescribeColumnSelection? Selection) FormatDescribeColumns(
        IReadOnlyList<ColumnInfo> rows,
        bool compact,
        bool includeDefaults,
        bool includeDescriptions,
        string[]? selectedColumns,
        string? columnPattern)
    {
        var filter = NormalizeSelectedColumns(selectedColumns).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pattern = string.IsNullOrWhiteSpace(columnPattern) ? null : columnPattern.Trim();
        var parts = pattern?.Split(['*', '%']);
        var matches = rows
            .Where(row => (filter.Count == 0 || filter.Contains(row.Name))
                && (parts is null || MatchesColumnPattern(row.Name, parts)))
            .ToArray();
        var selection = BuildDescribeColumnSelection(selectedColumns, matches, pattern);
        object[] columns = compact
            ? matches.Select(row => FormatCompactColumn(row, includeDefaults, includeDescriptions)).ToArray()
            : FormatStructuredColumns(matches, includeDefaults, includeDescriptions);
        return (columns, selection);
    }

    private static bool MatchesColumnPattern(string name, string[] parts)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (parts.Length == 1)
        {
            return name.Contains(parts[0], comparison);
        }

        // Only * and % are wildcards. Anchor the two ends and match literal segments in order.
        if (!name.StartsWith(parts[0], comparison) || !name.EndsWith(parts[^1], comparison))
        {
            return false;
        }

        var position = parts[0].Length;
        for (var i = 1; i < parts.Length - 1; i++)
        {
            var index = name.IndexOf(parts[i], position, comparison);
            if (index < 0)
            {
                return false;
            }

            position = index + parts[i].Length;
        }

        return position <= name.Length - parts[^1].Length;
    }

    internal static string FormatCompactColumn(ColumnInfo row, bool includeDefaults, bool includeDescriptions)
    {
        var type = row.DataType.ToLowerInvariant() switch
        {
            "nvarchar" or "varchar" or "nchar" or "char" =>
                $"{row.DataType}({(row.MaxLengthCharacters == -1 ? "max" : row.MaxLengthCharacters)})",
            "varbinary" or "binary" => $"{row.DataType}({(row.MaxLengthBytes == -1 ? "max" : row.MaxLengthBytes)})",
            "decimal" or "numeric" => $"{row.DataType}({row.Precision},{row.Scale})",
            "time" or "datetime2" or "datetimeoffset" => $"{row.DataType}({row.Scale})",
            "float" when row.Precision != 53 => $"float({row.Precision})",
            _ => row.DataType
        };
        var text = $"{row.Name}: {type} {(row.Nullable ? "NULL" : "NOT NULL")}";
        if (row.Identity) text += " IDENTITY";
        if (row.Computed) text += " COMPUTED";
        if (includeDefaults && !string.IsNullOrWhiteSpace(row.DefaultDefinition))
        {
            text += $" DEFAULT {row.DefaultDefinition.Trim()}";
        }

        if (includeDescriptions && !string.IsNullOrWhiteSpace(row.Description))
        {
            text += $" -- {row.Description.Trim()}";
        }

        return text;
    }

    internal static object[] FormatStructuredColumns(IEnumerable<ColumnInfo> rows, bool includeDefaults, bool includeDescriptions)
    {
        return rows
            .Select(row =>
            {
                var item = new Dictionary<string, object?>
                {
                    ["ordinal"] = row.Ordinal,
                    ["name"] = row.Name,
                    ["dataType"] = row.DataType,
                    ["maxLengthBytes"] = row.MaxLengthBytes,
                    ["maxLengthCharacters"] = row.MaxLengthCharacters,
                    ["precision"] = row.Precision,
                    ["scale"] = row.Scale,
                    ["nullable"] = row.Nullable,
                    ["identity"] = row.Identity,
                    ["computed"] = row.Computed,
                    ["computedDefinition"] = row.ComputedDefinition
                };
                if (includeDefaults)
                {
                    item["defaultConstraintName"] = row.DefaultConstraintName;
                    item["defaultDefinition"] = row.DefaultDefinition;
                }

                if (includeDescriptions)
                {
                    item["description"] = row.Description;
                }

                return (object)item;
            })
            .ToArray();
    }

    private static string[] NormalizeSelectedColumns(string[]? selectedColumns) => selectedColumns?
        .Where(column => !string.IsNullOrWhiteSpace(column))
        .Select(column => column.Trim())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray() ?? [];

    internal static DescribeColumnSelection? BuildDescribeColumnSelection(
        string[]? selectedColumns,
        IReadOnlyCollection<object> returnedColumns,
        string? pattern = null)
    {
        var requested = NormalizeSelectedColumns(selectedColumns);
        if (requested.Length == 0 && pattern is null)
        {
            return null;
        }

        var matchedNames = returnedColumns.Select(column => column switch
        {
            ColumnInfo row => row.Name,
            IReadOnlyDictionary<string, object?> item when item.TryGetValue("name", out var name) => name?.ToString(),
            _ => null
        }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matched = requested.Where(matchedNames.Contains).ToArray();
        var missing = requested.Where(column => !matchedNames.Contains(column)).ToArray();
        return new DescribeColumnSelection(
            requested,
            matched,
            missing,
            missing.Length == 0,
            returnedColumns.Count,
            missing.Length == 0
                ? null
                : pattern is null
                    ? "Some requested columns were not found. Use describe_table without columns or find_objects with column to inspect current names."
                    : "Some requested columns were missing or excluded by columnPattern.",
            pattern);
    }

    internal static object[] GroupTriggerEvents(IEnumerable<TriggerEventRow> rows)
    {
        return rows.GroupBy(row => row.Id).Select(group =>
        {
            var trigger = group.First();
            return new
            {
                trigger.Name,
                trigger.IsDisabled,
                isInsteadOfTrigger = trigger.IsInsteadOf,
                trigger.IsInsteadOf,
                events = group.Select(row => row.EventName).OfType<string>().Distinct().ToArray(),
                trigger.CreateDate,
                trigger.ModifyDate
            };
        }).ToArray();
    }

    internal static int? NormalizeMaxLengthBytes(short maxLength)
    {
        return maxLength < 0 ? -1 : maxLength;
    }

    internal static int? NormalizeMaxLengthCharacters(short maxLength, string dataType)
    {
        if (dataType.Equals("nvarchar", StringComparison.OrdinalIgnoreCase)
            || dataType.Equals("nchar", StringComparison.OrdinalIgnoreCase)
            || dataType.Equals("sysname", StringComparison.OrdinalIgnoreCase))
        {
            return maxLength < 0 ? -1 : maxLength / 2;
        }

        if (dataType.Equals("varchar", StringComparison.OrdinalIgnoreCase)
            || dataType.Equals("char", StringComparison.OrdinalIgnoreCase))
        {
            return maxLength < 0 ? -1 : maxLength;
        }

        return null;
    }

    internal static int? NormalizeResultMaxLengthCharacters(int? maxLength, string? systemTypeName)
    {
        if (maxLength is null || string.IsNullOrWhiteSpace(systemTypeName))
        {
            return null;
        }

        if (systemTypeName.StartsWith("nvarchar", StringComparison.OrdinalIgnoreCase)
            || systemTypeName.StartsWith("nchar", StringComparison.OrdinalIgnoreCase)
            || systemTypeName.StartsWith("sysname", StringComparison.OrdinalIgnoreCase))
        {
            return maxLength < 0 ? -1 : maxLength / 2;
        }

        if (systemTypeName.StartsWith("varchar", StringComparison.OrdinalIgnoreCase)
            || systemTypeName.StartsWith("char", StringComparison.OrdinalIgnoreCase))
        {
            return maxLength < 0 ? -1 : maxLength;
        }

        return null;
    }

    internal static DescribeTablePreset BuildDescribeTablePreset(string? mode)
    {
        var normalized = string.IsNullOrWhiteSpace(mode)
            ? "shape"
            : mode.Trim().ToLowerInvariant();
        return normalized switch
        {
            "compact" or "summary" => new DescribeTablePreset("compact", false, false, false, false, false),
            "shape" => new DescribeTablePreset(normalized, false, false, false, false, false),
            "write_contract" => new DescribeTablePreset(normalized, false, true, true, true, false),
            "keys" => new DescribeTablePreset(normalized, true, true, true, false, false),
            "performance" => new DescribeTablePreset(normalized, true, false, false, false, false),
            "full" => new DescribeTablePreset(normalized, true, true, true, true, true, true),
            _ => throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Invalid describe_table mode.",
                mode,
                "Use compact, shape, write_contract, keys, performance, or full.")
        };
    }
}

internal sealed record ColumnMatchRow(
    string Schema, string ObjectName, string ObjectType, string ObjectTypeDesc,
    string ColumnName, string DataType, short MaxLength, byte Precision, byte Scale,
    bool Nullable, int Ordinal, string? Description);

internal sealed record TriggerEventRow(
    int Id, string Name, string? EventName, bool IsDisabled, bool IsInsteadOf, DateTime CreateDate, DateTime ModifyDate);
