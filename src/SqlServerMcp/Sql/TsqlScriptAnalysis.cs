namespace SqlServerMcp.Sql;

internal sealed record TsqlScriptAnalysis(
    bool SyntaxValid,
    bool HasCreateOrAlter,
    TsqlModuleAnalysis[] Modules,
    TsqlObjectReference[] ObjectReferences,
    TsqlColumnReference[] ColumnReferences,
    TsqlUserTypeReference[] UserTypes,
    TsqlTempTable[] TempTables,
    TsqlTempTableReference[] ExternalTempTables,
    TsqlTableVariable[] TableVariables,
    string[] CteNames,
    TsqlValidationDiagnostic[] Diagnostics)
{
    public TsqlModuleTarget? Module => Modules.FirstOrDefault()?.Target;

    public TsqlParameterDefinition[] Parameters => Modules.FirstOrDefault()?.Parameters ?? [];
}

internal sealed record TsqlModuleAnalysis(TsqlModuleTarget Target, TsqlParameterDefinition[] Parameters);

internal sealed record TsqlValidationDiagnostic(
    string Category,
    string Severity,
    string Message,
    int? Line,
    int? Column,
    string? Reference,
    string? Suggestion);

internal sealed record TsqlModuleTarget(
    string Schema,
    string Name,
    string Type,
    int Line,
    int Column);

internal sealed record TsqlObjectReference(
    string Schema,
    string Name,
    string Kind,
    int Line,
    int Column,
    string? Database,
    string? Server);

internal sealed record TsqlColumnReference(
    string[] Identifiers,
    int Line,
    int Column,
    TsqlColumnBinding? Binding,
    string? InconclusiveReason,
    int? ScopeStartOffset);

internal sealed record TsqlColumnBinding(
    string Kind,
    string? Schema,
    string Name,
    IReadOnlySet<string> Columns);

internal sealed record TsqlUserTypeReference(string Schema, string Name, int Line, int Column);

internal sealed record TsqlParameterDefinition(string Name, string DataType, int Line, int Column);

internal sealed record TsqlTempTable(
    string Name,
    int Line,
    int Column,
    IReadOnlySet<string> Columns);

internal sealed record TsqlTempTableReference(string Name, int Line, int Column);

internal sealed record TsqlTableVariable(
    string Name,
    int Line,
    int Column,
    IReadOnlySet<string> Columns);
