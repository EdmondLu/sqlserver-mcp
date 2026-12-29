using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

internal sealed class DdlModuleValidator(DdlDeploymentPolicy policy, DdlPlanBuilder plan)
{
    internal void ValidateProcedureStatement(
        ProcedureStatementBody statement,
        bool isCreate,
        string label)
    {
        if (statement.MethodSpecifier is not null)
        {
            plan.Rejections.Add(new DdlRejection(statement.StartLine, statement.StartColumn, "CLR EXTERNAL NAME procedures are not allowed."));
            return;
        }

        if (statement.ProcedureReference?.Number is not null)
        {
            plan.Rejections.Add(new DdlRejection(statement.StartLine, statement.StartColumn, "Numbered stored procedures are not allowed."));
            return;
        }

        if (statement.IsForReplication)
        {
            plan.Rejections.Add(new DdlRejection(statement.StartLine, statement.StartColumn, "FOR REPLICATION procedures are not allowed."));
            return;
        }

        var target = policy.ResolveTargetObject(statement.ProcedureReference?.Name, DdlTargetKind.Procedure, statement, plan.Rejections);
        if (target is null)
        {
            return;
        }

        plan.AddModule(label, target, isCreate);
    }

    internal void ValidateFunctionStatement(
        FunctionStatementBody statement,
        bool isCreate,
        string label)
    {
        if (statement.MethodSpecifier is not null)
        {
            plan.Rejections.Add(new DdlRejection(statement.StartLine, statement.StartColumn, "CLR EXTERNAL NAME functions are not allowed."));
            return;
        }

        var target = policy.ResolveTargetObject(statement.Name, DdlTargetKind.Function, statement, plan.Rejections);
        if (target is null)
        {
            return;
        }

        plan.AddModule(label, target, isCreate);
    }

    internal void ValidateViewStatement(
        ViewStatementBody statement,
        bool isCreate,
        string label)
    {
        var target = policy.ResolveTargetObject(statement.SchemaObjectName, DdlTargetKind.View, statement, plan.Rejections);
        if (target is null)
        {
            return;
        }

        plan.AddModule(label, target, isCreate);
    }

    internal void ValidateTriggerStatement(
        TriggerStatementBody statement,
        bool isCreate,
        string label)
    {
        if (statement.MethodSpecifier is not null)
        {
            plan.Rejections.Add(new DdlRejection(statement.StartLine, statement.StartColumn, "CLR EXTERNAL NAME triggers are not allowed."));
            return;
        }

        if (statement.TriggerObject is null || statement.TriggerObject.TriggerScope != TriggerScope.Normal)
        {
            plan.Rejections.Add(new DdlRejection(
                statement.StartLine,
                statement.StartColumn,
                "Database-level or server-level DDL triggers are not allowed; only table/view DML triggers are permitted."));
            return;
        }

        var parentTable = policy.ResolveTargetObject(statement.TriggerObject.Name, DdlTargetKind.Table, statement.TriggerObject, plan.Rejections);
        var target = policy.ResolveTargetObject(statement.Name, DdlTargetKind.Trigger, statement, plan.Rejections);
        if (target is null || parentTable is null)
        {
            return;
        }

        plan.AddModule(label, target, isCreate);
    }

    internal void ValidatePairedDropObjects(
        DropObjectsStatement statement,
        DdlTargetKind kind,
        bool insideConditionalIf,
        string label)
    {
        if (!insideConditionalIf && !statement.IsIfExists)
        {
            plan.Rejections.Add(new DdlRejection(
                statement.StartLine,
                statement.StartColumn,
                $"{label} must use IF EXISTS or an IF OBJECT_ID(...) IS NOT NULL guard so deployment remains idempotent when the target does not yet exist."));
            return;
        }

        if (statement.Objects.Count != 1)
        {
            plan.Rejections.Add(new DdlRejection(
                statement.StartLine,
                statement.StartColumn,
                $"{label} must target exactly one object per statement."));
            return;
        }

        var target = policy.ResolveTargetObject(statement.Objects[0], kind, statement, plan.Rejections);
        if (target is null)
        {
            return;
        }

        plan.AddModule(label, target);
        plan.RecordDrop(target, statement);
    }
}
