using SqlServerMcp.Sql;
using static SqlServerMcp.Sql.TableDescription;

namespace SqlServerMcp.Features;

internal sealed class TableSchemaService(Func<string, string, CancellationToken, Task<TableStructure>> readStructure)
{
    internal async Task<object> DescribeTableAsync(
        string schema,
        string name,
        string? mode,
        string[]? selectedColumns,
        bool? includeIndexes,
        bool? includeConstraints,
        bool? includeForeignKeys,
        bool? includeDefaults,
        bool? includeDescriptions,
        CancellationToken cancellationToken,
        string? columnPattern = null,
        bool? includeTriggers = null)
    {
        var preset = BuildDescribeTablePreset(mode).WithOverrides(includeIndexes, includeConstraints,
            includeForeignKeys, includeDefaults, includeDescriptions, includeTriggers);
        var structure = await readStructure(schema, name, cancellationToken);
        var (columns, selection) = FormatDescribeColumns(structure.Rows, preset.Mode == "compact",
            preset.IncludeDefaults, preset.IncludeDescriptions, selectedColumns, columnPattern);

        return BuildTableDescription(structure, preset, columns, selection,
            preset.IncludeIndexes ? await structure.ReadIndexes() : null,
            preset.IncludeConstraints ? await structure.ReadConstraints() : null,
            preset.IncludeForeignKeys ? await structure.ReadForeignKeys() : null,
            preset.IncludeTriggers ? await structure.ReadTriggers() : null);
    }
}
