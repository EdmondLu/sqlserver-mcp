using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

internal sealed class TsqlBatchSymbols
{
    private HashSet<string> DeclaredVariables { get; } = new(StringComparer.OrdinalIgnoreCase);

    private List<TsqlVariableReference> VariableReferences { get; } = [];

    private HashSet<TsqlVariableIdentity> ExecuteParameterLabels { get; } = [];

    public List<TsqlUserTypeReference> UserTypes { get; } = [];

    public List<TsqlParameterDefinition> Parameters { get; } = [];

    public Dictionary<string, TsqlTableVariable> TableVariables { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Declare(ProcedureParameter node)
    {
        DeclaredVariables.Add(node.VariableName.Value);
        AddUserType(node.DataType);
        Parameters.Add(new TsqlParameterDefinition(
            node.VariableName.Value,
            ReadDataTypeName(node.DataType),
            node.StartLine,
            node.StartColumn));
    }

    public void Declare(DeclareVariableElement node)
    {
        DeclaredVariables.Add(node.VariableName.Value);
        AddUserType(node.DataType);
    }

    public void Declare(DeclareTableVariableStatement node)
    {
        var name = node.Body.VariableName.Value;
        DeclaredVariables.Add(name);
        var columns = node.Body.Definition.ColumnDefinitions
            .Select(column => column.ColumnIdentifier.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        TableVariables[name] = new TsqlTableVariable(
            name,
            node.StartLine,
            node.StartColumn,
            columns);
    }

    public void AddReference(VariableReference node)
    {
        VariableReferences.Add(new TsqlVariableReference(
            node.Name,
            node.StartLine,
            node.StartColumn,
            node.StartOffset));
    }

    public void AddParameterLabel(ExecuteParameter node)
    {
        if (node.Variable is not null)
        {
            ExecuteParameterLabels.Add(new TsqlVariableIdentity(
                node.Variable.Name,
                node.Variable.StartOffset));
        }
    }

    public void AddUserType(DataTypeReference? dataType)
    {
        if (dataType is not UserDataTypeReference userType)
        {
            return;
        }

        var name = ReadObjectName(userType.Name);
        UserTypes.Add(new TsqlUserTypeReference(
            name.Schema,
            name.Name,
            userType.StartLine,
            userType.StartColumn));
    }

    public static IEnumerable<TsqlValidationDiagnostic> FindDuplicateParameters(IEnumerable<TsqlModuleAnalysis> modules)
    {
        foreach (var module in modules)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var parameter in module.Parameters)
            {
                if (names.Add(parameter.Name))
                {
                    continue;
                }

                yield return new TsqlValidationDiagnostic(
                    "duplicate_parameter",
                    "error",
                    $"Parameter '{parameter.Name}' is declared more than once in '{module.Target.Schema}.{module.Target.Name}'.",
                    parameter.Line,
                    parameter.Column,
                    parameter.Name,
                    "Use a unique name for each module parameter.");
            }
        }
    }

    public IEnumerable<TsqlValidationDiagnostic> FindUndeclaredVariables()
    {
        return VariableReferences
            .Where(reference => !reference.Name.StartsWith("@@", StringComparison.Ordinal))
            .Where(reference => !ExecuteParameterLabels.Contains(
                new TsqlVariableIdentity(reference.Name, reference.StartOffset)))
            .Where(reference => !DeclaredVariables.Contains(reference.Name))
            .GroupBy(reference => new { reference.Name, reference.Line, reference.Column })
            .Select(group => new TsqlValidationDiagnostic(
                "undeclared_variable",
                "error",
                $"Variable '{group.Key.Name}' is referenced but not declared.",
                group.Key.Line,
                group.Key.Column,
                group.Key.Name,
                "Declare the variable or add it to the module parameter list."));
    }

    public static (string? Server, string? Database, string Schema, string Name) ReadObjectName(
        SchemaObjectName name)
    {
        return (
            name.ServerIdentifier?.Value,
            name.DatabaseIdentifier?.Value,
            name.SchemaIdentifier?.Value ?? "dbo",
            name.BaseIdentifier?.Value ?? string.Empty);
    }

    private static string ReadDataTypeName(DataTypeReference dataType)
    {
        return dataType switch
        {
            SqlDataTypeReference sqlType => sqlType.SqlDataTypeOption.ToString(),
            UserDataTypeReference userType => string.Join(
                ".",
                userType.Name.Identifiers.Select(identifier => identifier.Value)),
            _ => dataType.GetType().Name
        };
    }
}

internal sealed record TsqlVariableReference(
    string Name,
    int Line,
    int Column,
    int StartOffset);

internal sealed record TsqlVariableIdentity(string Name, int StartOffset);
