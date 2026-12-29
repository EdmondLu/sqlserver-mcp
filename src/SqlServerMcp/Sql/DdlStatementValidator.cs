using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

internal sealed class DdlStatementValidator(DdlDeploymentPolicy policy, DdlPlanBuilder plan)
{
    private readonly DdlModuleValidator _modules = new(policy, plan);
    private readonly DdlTableValidator _tables = new(policy, plan);
    private readonly DdlMetadataProcedureValidator _metadata = new(policy, plan);

    internal void ValidateBatch(TSqlBatch batch)
    {
        var hasModuleDdlInBatch = batch.Statements.Any(IsSingleBatchModuleStatement);
        if (hasModuleDdlInBatch && batch.Statements.Count > 1)
        {
            var moduleStmt = batch.Statements.First(IsSingleBatchModuleStatement);
            plan.Rejections.Add(new DdlRejection(
                moduleStmt.StartLine,
                moduleStmt.StartColumn,
                $"{moduleStmt.GetType().Name} must be the only statement in its batch; add a GO separator line around module definitions."));
        }

        foreach (var statement in batch.Statements)
        {
            plan.NextStatement();
            ValidateTopLevelStatement(statement, insideConditionalIf: false);
        }
    }

    private void ValidateTopLevelStatement(TSqlStatement statement, bool insideConditionalIf)
    {
        if (!policy.Authorized(statement, plan.Rejections)) return;
        switch (statement)
        {
            case PredicateSetStatement setStmt when !insideConditionalIf:
                ValidateSetStatement(setStmt);
                break;

            case CreateProcedureStatement createProc when !insideConditionalIf:
                _modules.ValidateProcedureStatement(createProc, isCreate: true, "CREATE PROCEDURE");
                break;

            case AlterProcedureStatement alterProc when !insideConditionalIf:
                _modules.ValidateProcedureStatement(alterProc, isCreate: false, "ALTER PROCEDURE");
                break;

            case CreateOrAlterProcedureStatement createOrAlterProc when !insideConditionalIf:
                _modules.ValidateProcedureStatement(createOrAlterProc, isCreate: true, "CREATE OR ALTER PROCEDURE");
                break;

            case CreateFunctionStatement createFunc when !insideConditionalIf:
                _modules.ValidateFunctionStatement(createFunc, isCreate: true, "CREATE FUNCTION");
                break;

            case AlterFunctionStatement alterFunc when !insideConditionalIf:
                _modules.ValidateFunctionStatement(alterFunc, isCreate: false, "ALTER FUNCTION");
                break;

            case CreateOrAlterFunctionStatement createOrAlterFunc when !insideConditionalIf:
                _modules.ValidateFunctionStatement(createOrAlterFunc, isCreate: true, "CREATE OR ALTER FUNCTION");
                break;

            case CreateViewStatement createView when !insideConditionalIf:
                _modules.ValidateViewStatement(createView, isCreate: true, "CREATE VIEW");
                break;

            case AlterViewStatement alterView when !insideConditionalIf:
                _modules.ValidateViewStatement(alterView, isCreate: false, "ALTER VIEW");
                break;

            case CreateOrAlterViewStatement createOrAlterView when !insideConditionalIf:
                _modules.ValidateViewStatement(createOrAlterView, isCreate: true, "CREATE OR ALTER VIEW");
                break;

            case CreateTriggerStatement createTrig when !insideConditionalIf:
                _modules.ValidateTriggerStatement(createTrig, isCreate: true, "CREATE TRIGGER");
                break;

            case AlterTriggerStatement alterTrig when !insideConditionalIf:
                _modules.ValidateTriggerStatement(alterTrig, isCreate: false, "ALTER TRIGGER");
                break;

            case CreateOrAlterTriggerStatement createOrAlterTrig when !insideConditionalIf:
                _modules.ValidateTriggerStatement(createOrAlterTrig, isCreate: true, "CREATE OR ALTER TRIGGER");
                break;

            case CreateTypeTableStatement createTypeTable when !insideConditionalIf:
                _tables.ValidateCreateTableTypeStatement(createTypeTable);
                break;

            case DropProcedureStatement dropProc:
                _modules.ValidatePairedDropObjects(dropProc, DdlTargetKind.Procedure, insideConditionalIf, "DROP PROCEDURE");
                break;

            case DropFunctionStatement dropFunc:
                _modules.ValidatePairedDropObjects(dropFunc, DdlTargetKind.Function, insideConditionalIf, "DROP FUNCTION");
                break;

            case DropViewStatement dropView:
                _modules.ValidatePairedDropObjects(dropView, DdlTargetKind.View, insideConditionalIf, "DROP VIEW");
                break;

            case DropTriggerStatement dropTrig:
                if (dropTrig.TriggerScope != TriggerScope.Normal)
                {
                    plan.Rejections.Add(new DdlRejection(
                        dropTrig.StartLine,
                        dropTrig.StartColumn,
                        "Database-level or server-level DDL triggers are not allowed."));
                    break;
                }

                _modules.ValidatePairedDropObjects(dropTrig, DdlTargetKind.Trigger, insideConditionalIf, "DROP TRIGGER");
                break;

            case DropTypeStatement dropType:
                _tables.ValidatePairedDropType(dropType, insideConditionalIf);
                break;

            case CreateTableStatement createTable:
                _tables.ValidateCreateTableStatement(createTable);
                break;

            case AlterTableStatement alterTable:
                _tables.ValidateAlterTableStatement(alterTable);
                break;

            case CreateIndexStatement createIndex:
                _tables.ValidateCreateIndexStatement(createIndex);
                break;

            case AlterIndexStatement alterIndex:
                _tables.ValidateAlterIndexStatement(alterIndex);
                break;

            case DropIndexStatement dropIndex:
                _tables.ValidateDropIndexStatement(dropIndex);
                break;

            case ExecuteStatement execStmt:
                _metadata.ValidateWhitelistedExecuteStatement(execStmt);
                break;

            case IfStatement ifStmt when !insideConditionalIf:
                ValidateConditionalIfStatement(ifStmt);
                break;

            case DropTableStatement dropTable:
                plan.Rejections.Add(new DdlRejection(
                    dropTable.StartLine,
                    dropTable.StartColumn,
                    "Top-level DROP TABLE is strictly forbidden to prevent persistent table data loss."));
                break;

            case TruncateTableStatement truncateTable:
                plan.Rejections.Add(new DdlRejection(
                    truncateTable.StartLine,
                    truncateTable.StartColumn,
                    "Top-level TRUNCATE TABLE is strictly forbidden."));
                break;

            default:
                plan.Rejections.Add(new DdlRejection(
                    statement.StartLine,
                    statement.StartColumn,
                    $"Top-level {statement.GetType().Name} is not allowed in controlled DDL deployment."));
                break;
        }
    }

    private void ValidateSetStatement(PredicateSetStatement setStmt)
    {
        const SetOptions allowedMask = SetOptions.AnsiNulls | SetOptions.QuotedIdentifier | SetOptions.NoCount;
        if (setStmt.Options == SetOptions.None || (setStmt.Options & ~allowedMask) != 0)
        {
            plan.Rejections.Add(new DdlRejection(
                setStmt.StartLine,
                setStmt.StartColumn,
                $"Top-level SET option '{setStmt.Options}' is not allowed; only SET ANSI_NULLS ON, SET QUOTED_IDENTIFIER ON, and SET NOCOUNT ON are permitted."));
            return;
        }

        if (!setStmt.IsOn)
        {
            var reason = (setStmt.Options & (SetOptions.AnsiNulls | SetOptions.QuotedIdentifier)) != 0
                ? $"SET {setStmt.Options} OFF is rejected because modules compiled with OFF fail at runtime (SQL Error 1934) on tables with filtered indexes, indexed views, or computed columns."
                : $"SET {setStmt.Options} OFF is not allowed; only SET NOCOUNT ON is permitted.";
            plan.Rejections.Add(new DdlRejection(
                setStmt.StartLine,
                setStmt.StartColumn,
                reason));
            return;
        }

        if ((setStmt.Options & SetOptions.AnsiNulls) != 0)
        {
            plan.HasExplicitAnsiNullsOn = true;
        }

        if ((setStmt.Options & SetOptions.QuotedIdentifier) != 0)
        {
            plan.HasExplicitQuotedIdentifierOn = true;
        }

        plan.StatementKinds.Add($"SET {setStmt.Options} ON");
    }

    private void ValidateConditionalIfStatement(IfStatement ifStmt)
    {
        if (ifStmt.ElseStatement is not null)
        {
            plan.Rejections.Add(new DdlRejection(
                ifStmt.ElseStatement.StartLine,
                ifStmt.ElseStatement.StartColumn,
                "Top-level IF ... ELSE branching is not allowed; use simple idempotent IF guards without ELSE."));
            return;
        }

        var predicateVisitor = new DdlMetadataPredicateVisitor();
        ifStmt.Predicate.Accept(predicateVisitor);
        plan.Rejections.AddRange(predicateVisitor.Rejections);

        var childStatements = ifStmt.ThenStatement is BeginEndBlockStatement block
            ? block.StatementList.Statements
            : [ifStmt.ThenStatement];
        if (childStatements.Count == 0)
        {
            plan.Rejections.Add(new DdlRejection(ifStmt.StartLine, ifStmt.StartColumn, "IF block contains no statements."));
            return;
        }

        foreach (var child in childStatements)
        {
            if (IsSingleBatchModuleStatement(child) || child is CreateTypeTableStatement)
            {
                plan.Rejections.Add(new DdlRejection(
                    child.StartLine,
                    child.StartColumn,
                    $"{child.GetType().Name} must be a top-level statement in its own batch, not nested inside IF."));
                continue;
            }

            plan.NextStatement();
            ValidateTopLevelStatement(child, insideConditionalIf: true);
        }
    }

    private static bool IsSingleBatchModuleStatement(TSqlStatement statement)
    {
        return statement is ProcedureStatementBody
            or FunctionStatementBody
            or ViewStatementBody
            or TriggerStatementBody;
    }
}
