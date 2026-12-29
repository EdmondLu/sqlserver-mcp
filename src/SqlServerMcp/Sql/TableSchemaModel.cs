namespace SqlServerMcp.Sql;

internal sealed record TableScriptAnalysis(
    bool SyntaxValid,
    TableSchemaModel? Table,
    TableScriptDiagnostic[] Diagnostics);

internal sealed record TableScriptDiagnostic(
    string Category,
    string Severity,
    string Message,
    int? Line,
    int? Column);

internal sealed record TableSchemaModel(
    string Schema,
    string Name,
    TableColumnSpec[] Columns,
    TableIndexSpec[] Indexes,
    TableKeyConstraintSpec[] KeyConstraints,
    TableDefaultConstraintSpec[] DefaultConstraints,
    TableCheckConstraintSpec[] CheckConstraints,
    TableForeignKeySpec[] ForeignKeys,
    string? Description = null);

internal sealed record TableColumnSpec(
    int Ordinal,
    string Name,
    string TypeSignature,
    bool? Nullable,
    bool Identity,
    bool Computed,
    string? ComputedDefinition,
    string? DefaultConstraintName,
    string? DefaultDefinition,
    string? Description = null);

internal interface INamedTableElement
{
    string? Name { get; }
}

internal sealed record TableIndexSpec(
    string? Name,
    string Type,
    bool Unique,
    bool PrimaryKey,
    TableKeyColumnSpec[] KeyColumns,
    string[] IncludedColumns,
    string? FilterDefinition) : INamedTableElement;

internal sealed record TableKeyColumnSpec(string Name, bool Descending);

internal sealed record TableKeyConstraintSpec(
    string? Name,
    string Type,
    TableKeyColumnSpec[] Columns) : INamedTableElement;

internal sealed record TableDefaultConstraintSpec(
    string? Name,
    string Column,
    string Definition) : INamedTableElement;

internal sealed record TableCheckConstraintSpec(
    string? Name,
    string Definition) : INamedTableElement;

internal sealed record TableForeignKeySpec(
    string? Name,
    string[] ParentColumns,
    string ReferencedSchema,
    string ReferencedTable,
    string[] ReferencedColumns,
    string DeleteAction,
    string UpdateAction) : INamedTableElement;

internal sealed record TableStructureComparison(
    bool Equivalent,
    TableStructureDifference[] Differences);

internal sealed record TableStructureDifference(
    string Section,
    string Name,
    string Kind,
    object? Expected,
    object? Actual);
