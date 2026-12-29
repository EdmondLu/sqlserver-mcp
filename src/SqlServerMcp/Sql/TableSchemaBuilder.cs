using Microsoft.SqlServer.TransactSql.ScriptDom;
using static SqlServerMcp.Sql.TableSchemaNormalization;

namespace SqlServerMcp.Sql;

internal sealed class TableSchemaBuilder
{
    private readonly string _schema;
    private readonly string _name;
    private readonly List<TableColumnSpec> _columns = [];
    private readonly List<TableIndexSpec> _indexes = [];
    private readonly List<TableKeyConstraintSpec> _keyConstraints = [];
    private readonly List<TableDefaultConstraintSpec> _defaultConstraints = [];
    private readonly List<TableCheckConstraintSpec> _checkConstraints = [];
    private readonly List<TableForeignKeySpec> _foreignKeys = [];
    private readonly Dictionary<string, string?> _columnDescriptions = new(StringComparer.OrdinalIgnoreCase);
    private string? _description;

    public TableSchemaBuilder(string schema, string name)
    {
        _schema = schema;
        _name = name;
    }

    public void ApplyDefinition(
        TableDefinition definition,
        string script,
        ICollection<TableScriptDiagnostic> diagnostics)
    {
        foreach (var column in definition.ColumnDefinitions)
        {
            AddColumn(column, script, diagnostics);
        }

        foreach (var constraint in definition.TableConstraints)
        {
            AddConstraint(constraint, null, script, diagnostics);
        }

        foreach (var index in definition.Indexes)
        {
            AddIndex(index, script, diagnostics);
        }
    }

    public void AlterColumn(
        AlterTableAlterColumnStatement statement,
        string script,
        ICollection<TableScriptDiagnostic> diagnostics)
    {
        var index = _columns.FindIndex(column => column.Name.Equals(statement.ColumnIdentifier.Value, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            diagnostics.Add(new TableScriptDiagnostic(
                "alter_column_missing",
                "warning",
                $"ALTER COLUMN references unknown column '{statement.ColumnIdentifier.Value}'.",
                statement.StartLine,
                statement.StartColumn));
            return;
        }

        var existing = _columns[index];
        var nullable = statement.AlterTableAlterColumnOption switch
        {
            AlterTableAlterColumnOption.Null => true,
            AlterTableAlterColumnOption.NotNull => false,
            _ => existing.Nullable
        };
        _columns[index] = existing with
        {
            TypeSignature = BuildTypeSignature(statement.DataType, script),
            Nullable = nullable
        };
    }

    public void DropElements(
        AlterTableDropTableElementStatement statement,
        ICollection<TableScriptDiagnostic> diagnostics)
    {
        foreach (var element in statement.AlterTableDropTableElements)
        {
            var removed = element.TableElementType switch
            {
                TableElementType.Column => _columns.RemoveAll(column => column.Name.Equals(element.Name.Value, StringComparison.OrdinalIgnoreCase)),
                TableElementType.Index => _indexes.RemoveAll(index => index.Name?.Equals(element.Name.Value, StringComparison.OrdinalIgnoreCase) == true),
                TableElementType.Constraint => RemoveConstraint(element.Name.Value),
                _ => 0
            };
            if (removed == 0)
            {
                diagnostics.Add(new TableScriptDiagnostic(
                    "drop_element_unresolved",
                    "warning",
                    $"DROP {element.TableElementType} '{element.Name.Value}' could not be resolved in the accumulated table model.",
                    element.StartLine,
                    element.StartColumn));
            }
        }
    }

    public void AddIndex(CreateIndexStatement statement, string script, ICollection<TableScriptDiagnostic> diagnostics)
    {
        CheckName(statement.Name, _indexes, "index", diagnostics);
        _indexes.Add(new TableIndexSpec(
            statement.Name?.Value,
            statement.Clustered == true ? "CLUSTERED" : "NONCLUSTERED",
            statement.Unique,
            false,
            statement.Columns.Select(ReadKeyColumn).ToArray(),
            statement.IncludeColumns.Select(ReadColumnName).ToArray(),
            NormalizeExpression(FragmentText(statement.FilterPredicate, script))));
    }

    public void DropIndex(string name)
    {
        _indexes.RemoveAll(index => index.Name?.Equals(name, StringComparison.OrdinalIgnoreCase) == true);
    }

    public void ApplyDescription(
        ExecuteStatement statement,
        ICollection<TableScriptDiagnostic> diagnostics,
        Action<SchemaObjectName> checkScope)
    {
        if (statement.ExecuteSpecification.ExecutableEntity is not ExecutableProcedureReference executable
            || executable.ProcedureReference.ProcedureReference?.Name.BaseIdentifier?.Value is not { } procedureName
            || (!procedureName.Equals("sp_addextendedproperty", StringComparison.OrdinalIgnoreCase)
                && !procedureName.Equals("sp_updateextendedproperty", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var parameters = new Dictionary<string, ScalarExpression>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in executable.Parameters.Where(parameter => parameter.Variable is not null))
        {
            if (!parameters.TryAdd(parameter.Variable.Name.TrimStart('@'), parameter.ParameterValue))
            {
                diagnostics.Add(new TableScriptDiagnostic(
                    "duplicate_parameter",
                    "error",
                    $"Extended property parameter '{parameter.Variable.Name}' is specified more than once.",
                    parameter.StartLine,
                    parameter.StartColumn));
                return;
            }
        }

        if (!TryReadLiteralValue(parameters, "name", out var propertyName)
            || !string.Equals(propertyName, "MS_Description", StringComparison.OrdinalIgnoreCase)
            || !TryReadLiteralValue(parameters, "level0type", out var level0Type)
            || !string.Equals(level0Type, "SCHEMA", StringComparison.OrdinalIgnoreCase)
            || !TryReadLiteralValue(parameters, "level0name", out var schema)
            || !string.Equals(schema, _schema, StringComparison.OrdinalIgnoreCase)
            || !TryReadLiteralValue(parameters, "level1type", out var level1Type)
            || !string.Equals(level1Type, "TABLE", StringComparison.OrdinalIgnoreCase)
            || !TryReadLiteralValue(parameters, "level1name", out var table)
            || !string.Equals(table, _name, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        checkScope(executable.ProcedureReference.ProcedureReference.Name);
        if (!TryReadLiteralValue(parameters, "value", out var value))
        {
            diagnostics.Add(new TableScriptDiagnostic(
                "description_value_unresolved",
                "warning",
                "MS_Description uses a non-literal value and could not be compared.",
                statement.StartLine,
                statement.StartColumn));
            return;
        }

        if (TryReadLiteralValue(parameters, "level2type", out var level2Type)
            && string.Equals(level2Type, "COLUMN", StringComparison.OrdinalIgnoreCase)
            && TryReadLiteralValue(parameters, "level2name", out var column)
            && !string.IsNullOrWhiteSpace(column))
        {
            _columnDescriptions[column] = value;
            return;
        }

        _description = value;
    }

    public TableSchemaModel Build() => new(
        _schema,
        _name,
        _columns
            .OrderBy(column => column.Ordinal)
            .Select(column => column with
            {
                Description = _columnDescriptions.GetValueOrDefault(column.Name)
            })
            .ToArray(),
        _indexes.ToArray(),
        _keyConstraints.ToArray(),
        _defaultConstraints.ToArray(),
        _checkConstraints.ToArray(),
        _foreignKeys.ToArray(),
        _description);

    private static bool TryReadLiteralValue(
        IReadOnlyDictionary<string, ScalarExpression> parameters,
        string name,
        out string? value)
    {
        value = null;
        if (!parameters.TryGetValue(name, out var expression))
        {
            return false;
        }

        value = expression switch
        {
            StringLiteral text => text.Value,
            NullLiteral => null,
            IntegerLiteral integer => integer.Value,
            NumericLiteral numeric => numeric.Value,
            _ => null
        };
        return expression is StringLiteral or NullLiteral or IntegerLiteral or NumericLiteral;
    }

    private void AddColumn(
        ColumnDefinition column,
        string script,
        ICollection<TableScriptDiagnostic> diagnostics)
    {
        var nullableConstraint = column.Constraints.OfType<NullableConstraintDefinition>().LastOrDefault();
        var nullable = column.ComputedColumnExpression is null
            ? nullableConstraint?.Nullable ?? true
            : nullableConstraint?.Nullable;
        var defaultConstraint = column.DefaultConstraint
            ?? column.Constraints.OfType<DefaultConstraintDefinition>().LastOrDefault();
        var spec = new TableColumnSpec(
            _columns.Count + 1,
            column.ColumnIdentifier.Value,
            BuildTypeSignature(column.DataType, script),
            nullable,
            column.IdentityOptions is not null,
            column.ComputedColumnExpression is not null,
            NormalizeExpression(FragmentText(column.ComputedColumnExpression, script)),
            defaultConstraint?.ConstraintIdentifier?.Value,
            NormalizeExpression(FragmentText(defaultConstraint?.Expression, script)));
        var existing = _columns.FindIndex(item => item.Name.Equals(spec.Name, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
        {
            diagnostics.Add(new TableScriptDiagnostic(
                "duplicate_column",
                "error",
                $"Column '{spec.Name}' is declared more than once.",
                column.StartLine,
                column.StartColumn));
            _columns[existing] = spec with { Ordinal = _columns[existing].Ordinal };
        }
        else
        {
            _columns.Add(spec);
        }

        if (defaultConstraint is not null)
        {
            CheckName(defaultConstraint.ConstraintIdentifier, Constraints, "constraint", diagnostics);
            _defaultConstraints.Add(new TableDefaultConstraintSpec(
                defaultConstraint.ConstraintIdentifier?.Value,
                spec.Name,
                spec.DefaultDefinition ?? string.Empty));
        }

        foreach (var constraint in column.Constraints.Where(value => value is not NullableConstraintDefinition and not DefaultConstraintDefinition))
        {
            AddConstraint(constraint, spec.Name, script, diagnostics);
        }

        if (column.Index is not null)
        {
            AddIndex(column.Index, script, diagnostics);
        }
    }

    private IEnumerable<INamedTableElement> Constraints =>
        _keyConstraints.Cast<INamedTableElement>().Concat(_defaultConstraints).Concat(_checkConstraints).Concat(_foreignKeys);

    private static void CheckName(
        Identifier? name,
        IEnumerable<INamedTableElement> elements,
        string kind,
        ICollection<TableScriptDiagnostic> diagnostics)
    {
        if (name is not null && elements.Any(item => name.Value.Equals(item.Name, StringComparison.OrdinalIgnoreCase)))
        {
            diagnostics.Add(new TableScriptDiagnostic(
                $"duplicate_{kind}",
                "error",
                $"The {kind} name '{name.Value}' is declared more than once.",
                name.StartLine,
                name.StartColumn));
        }
    }

    private void AddConstraint(
        ConstraintDefinition constraint,
        string? columnName,
        string script,
        ICollection<TableScriptDiagnostic> diagnostics)
    {
        CheckName(constraint.ConstraintIdentifier, Constraints, "constraint", diagnostics);
        switch (constraint)
        {
            case UniqueConstraintDefinition unique:
                {
                    var columns = unique.Columns.Count > 0
                        ? unique.Columns.Select(ReadKeyColumn).ToArray()
                        : columnName is null ? [] : [new TableKeyColumnSpec(columnName, false)];
                    var type = unique.IsPrimaryKey ? "PRIMARY_KEY" : "UNIQUE";
                    var name = unique.ConstraintIdentifier?.Value;
                    CheckName(unique.ConstraintIdentifier, _indexes, "index", diagnostics);
                    if (unique.IsPrimaryKey)
                    {
                        foreach (var keyColumn in columns)
                        {
                            var columnIndex = _columns.FindIndex(column => column.Name.Equals(keyColumn.Name, StringComparison.OrdinalIgnoreCase));
                            if (columnIndex >= 0)
                            {
                                _columns[columnIndex] = _columns[columnIndex] with { Nullable = false };
                            }
                        }
                    }

                    _keyConstraints.Add(new TableKeyConstraintSpec(name, type, columns));
                    _indexes.Add(new TableIndexSpec(
                        name,
                        unique.Clustered ?? unique.IsPrimaryKey ? "CLUSTERED" : "NONCLUSTERED",
                        true,
                        unique.IsPrimaryKey,
                        columns,
                        [],
                        string.Empty));
                    break;
                }
            case DefaultConstraintDefinition defaultConstraint when columnName is not null || defaultConstraint.Column is not null:
                {
                    var targetColumn = columnName ?? defaultConstraint.Column.Value;
                    var definition = NormalizeExpression(FragmentText(defaultConstraint.Expression, script));
                    _defaultConstraints.Add(new TableDefaultConstraintSpec(
                        defaultConstraint.ConstraintIdentifier?.Value,
                        targetColumn,
                        definition));
                    var targetIndex = _columns.FindIndex(column => column.Name.Equals(targetColumn, StringComparison.OrdinalIgnoreCase));
                    if (targetIndex >= 0)
                    {
                        _columns[targetIndex] = _columns[targetIndex] with
                        {
                            DefaultConstraintName = defaultConstraint.ConstraintIdentifier?.Value,
                            DefaultDefinition = definition
                        };
                    }

                    break;
                }
            case CheckConstraintDefinition check:
                _checkConstraints.Add(new TableCheckConstraintSpec(
                    check.ConstraintIdentifier?.Value,
                    NormalizeExpression(FragmentText(check.CheckCondition, script))));
                break;
            case ForeignKeyConstraintDefinition foreignKey:
                _foreignKeys.Add(new TableForeignKeySpec(
                    foreignKey.ConstraintIdentifier?.Value,
                    foreignKey.Columns.Count > 0
                        ? foreignKey.Columns.Select(identifier => identifier.Value).ToArray()
                        : columnName is null ? [] : [columnName],
                    foreignKey.ReferenceTableName.SchemaIdentifier?.Value ?? "dbo",
                    foreignKey.ReferenceTableName.BaseIdentifier?.Value ?? string.Empty,
                    foreignKey.ReferencedTableColumns.Select(identifier => identifier.Value).ToArray(),
                    NormalizeAction(foreignKey.DeleteAction),
                    NormalizeAction(foreignKey.UpdateAction)));
                break;
        }
    }

    private void AddIndex(IndexDefinition index, string script, ICollection<TableScriptDiagnostic> diagnostics)
    {
        CheckName(index.Name, _indexes, "index", diagnostics);
        var kind = index.IndexType?.IndexTypeKind?.ToString() ?? "NonClustered";
        _indexes.Add(new TableIndexSpec(
            index.Name?.Value,
            kind.StartsWith("Clustered", StringComparison.OrdinalIgnoreCase) ? "CLUSTERED" : "NONCLUSTERED",
            index.Unique,
            false,
            index.Columns.Select(ReadKeyColumn).ToArray(),
            index.IncludeColumns.Select(ReadColumnName).ToArray(),
            NormalizeExpression(FragmentText(index.FilterPredicate, script))));
    }

    private int RemoveConstraint(string name)
    {
        var removedDefaults = _defaultConstraints
            .Where(value => value.Name?.Equals(name, StringComparison.OrdinalIgnoreCase) == true)
            .ToArray();
        foreach (var value in removedDefaults)
        {
            var columnIndex = _columns.FindIndex(column => column.Name.Equals(value.Column, StringComparison.OrdinalIgnoreCase));
            if (columnIndex >= 0)
            {
                _columns[columnIndex] = _columns[columnIndex] with
                {
                    DefaultConstraintName = null,
                    DefaultDefinition = null
                };
            }
        }

        return _keyConstraints.RemoveAll(value => value.Name?.Equals(name, StringComparison.OrdinalIgnoreCase) == true)
               + _defaultConstraints.RemoveAll(value => value.Name?.Equals(name, StringComparison.OrdinalIgnoreCase) == true)
               + _checkConstraints.RemoveAll(value => value.Name?.Equals(name, StringComparison.OrdinalIgnoreCase) == true)
               + _foreignKeys.RemoveAll(value => value.Name?.Equals(name, StringComparison.OrdinalIgnoreCase) == true)
               + _indexes.RemoveAll(value => value.Name?.Equals(name, StringComparison.OrdinalIgnoreCase) == true);
    }

    private static string ReadColumnName(ColumnReferenceExpression expression) =>
        expression.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value ?? string.Empty;

    private static TableKeyColumnSpec ReadKeyColumn(ColumnWithSortOrder column) => new(
        ReadColumnName(column.Column),
        column.SortOrder == SortOrder.Descending);

    private static string NormalizeAction(DeleteUpdateAction action) => action switch
    {
        DeleteUpdateAction.Cascade => "CASCADE",
        DeleteUpdateAction.SetNull => "SET_NULL",
        DeleteUpdateAction.SetDefault => "SET_DEFAULT",
        _ => "NO_ACTION"
    };
}
