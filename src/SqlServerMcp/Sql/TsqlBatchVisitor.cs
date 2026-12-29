using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

internal sealed class TsqlBatchVisitor(TsqlTempTableScope sessionTempTables) : TSqlFragmentVisitor
{
    private readonly TsqlTempTableScope _moduleTempTables = new();

    public TsqlBatchSymbols Symbols { get; } = new();

    public TsqlQueryScopes Queries { get; } = new();

    public TsqlInsertAnalysis Inserts { get; } = new();

    public TsqlTempTableScope TempTables => Module is null ? sessionTempTables : _moduleTempTables;

    public List<TsqlTempTableReference> TempTableReferences { get; } = [];

    public List<TsqlObjectReference> ObjectReferences { get; } = [];

    public bool HasCreateOrAlter { get; private set; }

    public TsqlModuleTarget? Module { get; private set; }

    public bool HasDynamicSql { get; private set; }

    public int? DynamicSqlLine { get; private set; }

    public int? DynamicSqlColumn { get; private set; }

    public override void ExplicitVisit(ProcedureParameter node)
    {
        Symbols.Declare(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(DeclareVariableElement node)
    {
        Symbols.Declare(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(DeclareTableVariableStatement node)
    {
        Symbols.Declare(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(VariableReference node)
    {
        Symbols.AddReference(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(ExecuteParameter node)
    {
        Symbols.AddParameterLabel(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(UserDataTypeReference node)
    {
        Symbols.AddUserType(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(NamedTableReference node)
    {
        if (Queries.IsAliasOnlyTarget(node))
        {
            base.ExplicitVisit(node);
            return;
        }

        var objectName = TsqlBatchSymbols.ReadObjectName(node.SchemaObject);
        if (objectName.Name.Length > 0)
        {
            TsqlObjectReference? reference = null;
            if (!objectName.Name.StartsWith('@') && !objectName.Name.StartsWith('#'))
            {
                reference = new TsqlObjectReference(
                    objectName.Schema,
                    objectName.Name,
                    "table_or_view",
                    node.StartLine,
                    node.StartColumn,
                    objectName.Database,
                    objectName.Server);
                ObjectReferences.Add(reference);
            }
            else if (objectName.Name.StartsWith('#'))
            {
                TempTableReferences.Add(new TsqlTempTableReference(
                    objectName.Name,
                    node.StartLine,
                    node.StartColumn));
            }

            Queries.AddSource(node, objectName.Name, reference);
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(VariableTableReference node)
    {
        Queries.AddSource(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(QueryDerivedTable node)
    {
        Queries.AddSource(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(InlineDerivedTable node)
    {
        Queries.AddSource(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(QuerySpecification node)
    {
        Queries.AddScope(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(UpdateSpecification node)
    {
        Queries.AddModificationScope(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(DeleteSpecification node)
    {
        Queries.AddModificationScope(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(ColumnReferenceExpression node)
    {
        Queries.AddColumn(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(CommonTableExpression node)
    {
        Queries.AddCte(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(CreateTableStatement node)
    {
        TempTables.Declare(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(InsertSpecification node)
    {
        Inserts.Add(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(ExecutableStringList node)
    {
        HasDynamicSql = true;
        DynamicSqlLine ??= node.StartLine;
        DynamicSqlColumn ??= node.StartColumn;
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(ExecutableProcedureReference node)
    {
        var name = node.ProcedureReference?.ProcedureReference?.Name;
        if (name is not null)
        {
            var objectName = TsqlBatchSymbols.ReadObjectName(name);
            ObjectReferences.Add(new TsqlObjectReference(
                objectName.Schema,
                objectName.Name,
                "procedure_call",
                node.StartLine,
                node.StartColumn,
                objectName.Database,
                objectName.Server));
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(CreateOrAlterProcedureStatement node)
    {
        HasCreateOrAlter = true;
        Module = ReadModuleTarget(node.ProcedureReference?.Name, "procedure", node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(CreateProcedureStatement node)
    {
        Module = ReadModuleTarget(node.ProcedureReference?.Name, "procedure", node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(CreateOrAlterFunctionStatement node)
    {
        HasCreateOrAlter = true;
        Module = ReadModuleTarget(node.Name, "function", node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(CreateFunctionStatement node)
    {
        Module = ReadModuleTarget(node.Name, "function", node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(CreateOrAlterViewStatement node)
    {
        HasCreateOrAlter = true;
        Module = ReadModuleTarget(node.SchemaObjectName, "view", node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(CreateViewStatement node)
    {
        Module = ReadModuleTarget(node.SchemaObjectName, "view", node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(CreateOrAlterTriggerStatement node)
    {
        HasCreateOrAlter = true;
        Module = ReadModuleTarget(node.Name, "trigger", node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(CreateTriggerStatement node)
    {
        Module = ReadModuleTarget(node.Name, "trigger", node);
        base.ExplicitVisit(node);
    }

    public TsqlColumnReference[] ResolveColumnReferences()
    {
        return new TsqlColumnResolver(Queries, TempTables, Symbols.TableVariables).ResolveColumnReferences();
    }

    private static TsqlModuleTarget? ReadModuleTarget(
        SchemaObjectName? name,
        string type,
        TSqlFragment node)
    {
        if (name is null)
        {
            return null;
        }

        var objectName = TsqlBatchSymbols.ReadObjectName(name);
        return new TsqlModuleTarget(
            objectName.Schema,
            objectName.Name,
            type,
            node.StartLine,
            node.StartColumn);
    }
}
