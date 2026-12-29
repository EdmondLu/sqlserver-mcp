using System.Text.Json.Serialization;

namespace SqlServerMcp.Sql;

internal sealed record TableStructure(
    StructureObjectResolution Resolution, IReadOnlyList<ColumnInfo> Rows,
    Func<Task<object[]>> ReadIndexes, Func<Task<object>> ReadConstraints,
    Func<Task<object[]>> ReadForeignKeys, Func<Task<object[]>> ReadTriggers);

internal sealed record DescribeTablePreset(
    string Mode,
    bool IncludeIndexes,
    bool IncludeConstraints,
    bool IncludeForeignKeys,
    bool IncludeDefaults,
    bool IncludeDescriptions,
    bool IncludeTriggers = false)
{
    internal DescribeTablePreset WithOverrides(bool? indexes, bool? constraints, bool? foreignKeys,
        bool? defaults, bool? descriptions, bool? triggers) => this with
    {
        IncludeIndexes = indexes ?? IncludeIndexes,
        IncludeConstraints = constraints ?? IncludeConstraints,
        IncludeForeignKeys = foreignKeys ?? IncludeForeignKeys,
        IncludeDefaults = defaults ?? IncludeDefaults,
        IncludeDescriptions = descriptions ?? IncludeDescriptions,
        IncludeTriggers = triggers ?? IncludeTriggers
    };
}

internal sealed record ColumnInfo(
    int Ordinal,
    string Name,
    string DataType,
    int? MaxLengthBytes,
    int? MaxLengthCharacters,
    byte Precision,
    byte Scale,
    bool Nullable,
    bool Identity,
    bool Computed,
    string? ComputedDefinition,
    string? DefaultConstraintName,
    string? DefaultDefinition,
    string? Description);

internal sealed record ProfileColumnMetadata(
    string DataType,
    short MaxLength,
    byte Precision,
    byte Scale,
    bool Nullable);

internal sealed record IndexRow(
    int IndexId,
    string? IndexName,
    string TypeDesc,
    bool IsUnique,
    bool IsPrimaryKey,
    bool HasFilter,
    string? FilterDefinition,
    byte KeyOrdinal,
    int IndexColumnId,
    bool IsIncludedColumn,
    bool IsDescendingKey,
    string? ColumnName);

internal sealed record ForeignKeyRow(
    string Name,
    string ParentSchema,
    string ParentTable,
    string ParentColumn,
    string ReferencedSchema,
    string ReferencedTable,
    string ReferencedColumn,
    int Ordinal,
    string DeleteAction,
    string UpdateAction,
    bool IsDisabled,
    bool IsNotTrusted,
    string Direction);

internal sealed record DescribeColumnSelection(
    string[] Requested,
    string[] Matched,
    string[] Missing,
    bool AllMatched,
    int ReturnedCount,
    string? Hint,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ColumnPattern = null);
