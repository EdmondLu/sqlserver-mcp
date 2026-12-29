using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

internal sealed class DdlTableValidator(DdlDeploymentPolicy policy, DdlPlanBuilder plan)
{
    internal void ValidateCreateTableTypeStatement(CreateTypeTableStatement statement)
    {
        var target = policy.ResolveTargetObject(statement.Name, DdlTargetKind.UserTableType, statement, plan.Rejections);
        if (target is null)
        {
            return;
        }

        ValidateTableDefinitionReferences(statement.Definition, plan.Rejections);
        plan.AddTableType("CREATE TYPE AS TABLE", target, isCreate: true);
    }

    internal void ValidatePairedDropType(
        DropTypeStatement statement,
        bool insideConditionalIf)
    {
        if (!insideConditionalIf && !statement.IsIfExists)
        {
            plan.Rejections.Add(new DdlRejection(
                statement.StartLine,
                statement.StartColumn,
                "DROP TYPE must use IF EXISTS or an IF EXISTS(SELECT ... FROM sys.types ...) / IF TYPE_ID(...) IS NOT NULL guard."));
            return;
        }

        var target = policy.ResolveTargetObject(statement.Name, DdlTargetKind.UserTableType, statement, plan.Rejections);
        if (target is null)
        {
            return;
        }

        plan.AddTableType("DROP TYPE", target, isCreate: false);
        plan.RecordDrop(target, statement);
    }

    internal void ValidateCreateTableStatement(CreateTableStatement statement)
    {
        if (!policy.AllowAdditiveTableDdl)
        {
            plan.Rejections.Add(new DdlRejection(
                statement.StartLine,
                statement.StartColumn,
                "CREATE TABLE is disabled because deployment.allowAdditiveTableDdl=false."));
            return;
        }

        if (statement.AsFileTable || statement.SelectStatement is not null)
        {
            plan.Rejections.Add(new DdlRejection(
                statement.StartLine,
                statement.StartColumn,
                "FILETABLE and CREATE TABLE AS SELECT are not allowed."));
            return;
        }

        var target = policy.ResolveTargetObject(statement.SchemaObjectName, DdlTargetKind.Table, statement, plan.Rejections);
        if (target is null)
        {
            return;
        }

        ValidateTableDefinitionReferences(statement.Definition, plan.Rejections);
        plan.StatementKinds.Add("CREATE TABLE");
        plan.AddTable(target);
    }

    internal void ValidateAlterTableStatement(AlterTableStatement statement)
    {
        if (!policy.AllowAdditiveTableDdl)
        {
            plan.Rejections.Add(new DdlRejection(
                statement.StartLine,
                statement.StartColumn,
                "ALTER TABLE is disabled because deployment.allowAdditiveTableDdl=false."));
            return;
        }

        var target = policy.ResolveTargetObject(statement.SchemaObjectName, DdlTargetKind.Table, statement, plan.Rejections);
        if (target is null)
        {
            return;
        }

        switch (statement)
        {
            case AlterTableAddTableElementStatement addElements:
                ValidateTableDefinitionReferences(addElements.Definition, plan.Rejections);
                plan.StatementKinds.Add("ALTER TABLE ADD");
                break;

            case AlterTableAlterColumnStatement:
                plan.StatementKinds.Add("ALTER TABLE ALTER COLUMN");
                break;

            case AlterTableConstraintModificationStatement:
                plan.StatementKinds.Add("ALTER TABLE CONSTRAINT");
                break;

            case AlterTableTriggerModificationStatement:
                plan.StatementKinds.Add("ALTER TABLE TRIGGER");
                break;

            case AlterTableDropTableElementStatement dropElements:
                foreach (var element in dropElements.AlterTableDropTableElements)
                {
                    if (element.TableElementType != TableElementType.Constraint)
                    {
                        plan.Rejections.Add(new DdlRejection(
                            element.StartLine,
                            element.StartColumn,
                            $"ALTER TABLE ... DROP {element.TableElementType.ToString().ToUpperInvariant()} is forbidden to prevent column data loss; only explicit DROP CONSTRAINT is permitted."));
                        return;
                    }
                }

                plan.StatementKinds.Add("ALTER TABLE DROP CONSTRAINT");
                break;

            default:
                plan.Rejections.Add(new DdlRejection(
                    statement.StartLine,
                    statement.StartColumn,
                    $"{statement.GetType().Name} is not allowed; destructive or partition-switching ALTER TABLE operations are blocked."));
                return;
        }

        plan.AddTable(target);
    }

    internal void ValidateCreateIndexStatement(CreateIndexStatement statement)
    {
        if (!policy.AllowAdditiveTableDdl)
        {
            plan.Rejections.Add(new DdlRejection(
                statement.StartLine,
                statement.StartColumn,
                "CREATE INDEX is disabled because deployment.allowAdditiveTableDdl=false."));
            return;
        }

        var tableTarget = policy.ResolveTargetObject(statement.OnName, DdlTargetKind.Table, statement, plan.Rejections);
        if (tableTarget is null)
        {
            return;
        }

        plan.StatementKinds.Add("CREATE INDEX");
        plan.AddIndex(tableTarget, statement.Name.Value);
    }

    internal void ValidateAlterIndexStatement(AlterIndexStatement statement)
    {
        if (!policy.AllowAdditiveTableDdl)
        {
            plan.Rejections.Add(new DdlRejection(
                statement.StartLine,
                statement.StartColumn,
                "ALTER INDEX is disabled because deployment.allowAdditiveTableDdl=false."));
            return;
        }

        var tableTarget = policy.ResolveTargetObject(statement.OnName, DdlTargetKind.Table, statement, plan.Rejections);
        if (tableTarget is null)
        {
            return;
        }

        plan.StatementKinds.Add("ALTER INDEX");
        var indexName = statement.All ? "ALL" : statement.Name?.Value ?? "INDEX";
        plan.AddIndex(tableTarget, indexName);
    }

    internal void ValidateDropIndexStatement(DropIndexStatement statement)
    {
        if (!policy.AllowAdditiveTableDdl)
        {
            plan.Rejections.Add(new DdlRejection(
                statement.StartLine,
                statement.StartColumn,
                "DROP INDEX is disabled because deployment.allowAdditiveTableDdl=false."));
            return;
        }

        foreach (var clause in statement.DropIndexClauses)
        {
            if (clause is not DropIndexClause standardClause)
            {
                plan.Rejections.Add(new DdlRejection(
                    clause.StartLine,
                    clause.StartColumn,
                    "Use standard DROP INDEX <index_name> ON <schema.table> syntax."));
                continue;
            }

            var tableTarget = policy.ResolveTargetObject(standardClause.Object, DdlTargetKind.Table, standardClause, plan.Rejections);
            if (tableTarget is null)
            {
                continue;
            }

            plan.AddIndex(tableTarget, standardClause.Index.Value);
        }

        plan.StatementKinds.Add("DROP INDEX");
    }

    private static void ValidateTableDefinitionReferences(
        TableDefinition? definition,
        List<DdlRejection> rejections)
    {
        if (definition is null)
        {
            return;
        }

        foreach (var constraint in definition.TableConstraints.OfType<ForeignKeyConstraintDefinition>())
        {
            if (constraint.ReferenceTableName.ServerIdentifier is not null
                || constraint.ReferenceTableName.DatabaseIdentifier is not null)
            {
                rejections.Add(new DdlRejection(
                    constraint.StartLine,
                    constraint.StartColumn,
                    "Cross-database foreign key references are not allowed."));
            }
        }

        foreach (var column in definition.ColumnDefinitions)
        {
            foreach (var constraint in column.Constraints.OfType<ForeignKeyConstraintDefinition>())
            {
                if (constraint.ReferenceTableName.ServerIdentifier is not null
                    || constraint.ReferenceTableName.DatabaseIdentifier is not null)
                {
                    rejections.Add(new DdlRejection(
                        constraint.StartLine,
                        constraint.StartColumn,
                        "Cross-database foreign key references are not allowed."));
                }
            }
        }
    }
}
