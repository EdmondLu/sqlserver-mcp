using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;

namespace SqlServerMcp.Sql;

internal sealed class DdlMetadataProcedureValidator(DdlDeploymentPolicy policy, DdlPlanBuilder plan)
{
    private static readonly HashSet<string> AllowedExtendedPropertyProcs = new(StringComparer.OrdinalIgnoreCase)
    {
        "sp_addextendedproperty",
        "sp_updateextendedproperty",
        "sp_dropextendedproperty"
    };

    internal void ValidateWhitelistedExecuteStatement(ExecuteStatement statement)
    {
        var spec = statement.ExecuteSpecification;
        var procNameObj = (spec?.ExecutableEntity as ExecutableProcedureReference)
            ?.ProcedureReference?.ProcedureReference?.Name;
        if (spec is null
            || spec.LinkedServer is not null
            || spec.ExecuteContext is not null
            || spec.ExecutableEntity is not ExecutableProcedureReference procRef
            || procRef.AdHocDataSource is not null
            || procRef.ProcedureReference?.ProcedureVariable is not null
            || procRef.ProcedureReference?.ProcedureReference?.Number is not null
            || procNameObj is null)
        {
            plan.Rejections.Add(new DdlRejection(
                statement.StartLine,
                statement.StartColumn,
                "Top-level EXEC / dynamic SQL is forbidden; only literal calls to sys.sp_refreshview and sys.sp_addextendedproperty / sp_updateextendedproperty / sp_dropextendedproperty are permitted."));
            return;
        }

        if (procNameObj.ServerIdentifier is not null || procNameObj.DatabaseIdentifier is not null)
        {
            plan.Rejections.Add(new DdlRejection(
                statement.StartLine,
                statement.StartColumn,
                "Cross-database or server-qualified EXEC is forbidden."));
            return;
        }

        var procSchema = procNameObj.SchemaIdentifier?.Value;
        var procBaseName = procNameObj.BaseIdentifier?.Value ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(procSchema)
            && !procSchema.Equals("sys", StringComparison.OrdinalIgnoreCase))
        {
            plan.Rejections.Add(new DdlRejection(
                statement.StartLine,
                statement.StartColumn,
                $"Top-level EXEC '{procSchema}.{procBaseName}' is forbidden; business stored procedures cannot be executed by the deployment tool."));
            return;
        }

        foreach (var parameter in procRef.Parameters)
        {
            if (parameter.IsOutput
                || parameter.ParameterValue is not (StringLiteral or IntegerLiteral or NullLiteral or DefaultLiteral))
            {
                plan.Rejections.Add(new DdlRejection(
                    parameter.StartLine,
                    parameter.StartColumn,
                    $"Parameters to '{procBaseName}' must be compile-time literals without OUTPUT."));
                return;
            }
        }

        if (procBaseName.Equals("sp_refreshview", StringComparison.OrdinalIgnoreCase))
        {
            if (procRef.Parameters.Count != 1 || procRef.Parameters[0].ParameterValue is not StringLiteral viewLiteral)
            {
                plan.Rejections.Add(new DdlRejection(
                    statement.StartLine,
                    statement.StartColumn,
                    "sp_refreshview requires exactly one string literal view name."));
                return;
            }

            var parsedView = policy.ParseOneOrTwoPartLiteral(viewLiteral.Value, statement, plan.Rejections);
            if (parsedView is null)
            {
                return;
            }

            if (!policy.Authorized(statement, SqlPermission.View, plan.Rejections)) return;
            var viewTarget = new DdlTargetIdentity(DdlTargetKind.View, parsedView.Value.Schema, parsedView.Value.Name);
            plan.AddModule("EXEC sp_refreshview", viewTarget);
            return;
        }

        if (AllowedExtendedPropertyProcs.Contains(procBaseName))
        {
            var required = ExtendedPropertyPermissions(procBaseName, procRef.Parameters);
            if (required == SqlPermission.None)
            {
                plan.Rejections.Add(new DdlRejection(statement.StartLine, statement.StartColumn,
                    "Extended properties require valid literal arguments, a permitted schema and a supported object hierarchy."));
                return;
            }
            if (!policy.Authorized(statement, required, plan.Rejections)) return;
            plan.StatementKinds.Add($"EXEC {procBaseName}");
            return;
        }

        plan.Rejections.Add(new DdlRejection(
            statement.StartLine,
            statement.StartColumn,
            $"Top-level EXEC '{procBaseName}' is forbidden; only sys.sp_refreshview and sys.sp_addextendedproperty / sp_updateextendedproperty / sp_dropextendedproperty are allowed."));
    }

    private SqlPermission ExtendedPropertyPermissions(string procedure, IList<ExecuteParameter> parameters)
    {
        // Positional arguments can precede named ones. DROP has no @value slot.
        string[] signature = procedure.Equals("sp_dropextendedproperty", StringComparison.OrdinalIgnoreCase)
            ? ["@name", "@level0type", "@level0name", "@level1type", "@level1name", "@level2type", "@level2name"]
            : ["@name", "@value", "@level0type", "@level0name", "@level1type", "@level1name", "@level2type", "@level2name"];
        if (parameters.Count > signature.Length) return SqlPermission.None;

        var arguments = new Dictionary<string, ScalarExpression>(StringComparer.OrdinalIgnoreCase);
        var named = false;
        for (var i = 0; i < parameters.Count; i++)
        {
            var parameter = parameters[i];
            var key = parameter.Variable?.Name;
            if (key != null)
            {
                named = true;
                if (!signature.Contains(key, StringComparer.OrdinalIgnoreCase)) return SqlPermission.None;
            }
            else if (named) return SqlPermission.None;
            if (!arguments.TryAdd(key ?? signature[i], parameter.ParameterValue)) return SqlPermission.None;
        }

        string? Text(string key) => (arguments.GetValueOrDefault(key) as StringLiteral)?.Value;
        // SQL comparisons pad with spaces. Never treat a padded child type as an absent level.
        string? Kind(string key) => Text(key)?.TrimEnd(' ').ToUpperInvariant();

        if (string.IsNullOrWhiteSpace(Text("@name")) || Kind("@level0type") != "SCHEMA"
            || Text("@level0name") is not { } schema || !policy.IsPermittedSchema(schema)
            || string.IsNullOrWhiteSpace(Text("@level1name")))
            return SqlPermission.None;

        var parent = Kind("@level1type");
        var permission = parent switch
        {
            "TABLE" => SqlPermission.AlterTable,
            "VIEW" => SqlPermission.View,
            "PROCEDURE" => SqlPermission.Procedure,
            "FUNCTION" => SqlPermission.Function,
            "TYPE" => SqlPermission.TableType,
            _ => SqlPermission.None
        };
        if (arguments.GetValueOrDefault("@level2type") is null or NullLiteral or DefaultLiteral
            && arguments.GetValueOrDefault("@level2name") is null or NullLiteral or DefaultLiteral)
            return permission;

        if (string.IsNullOrWhiteSpace(Text("@level2name"))) return SqlPermission.None;
        return (parent, Kind("@level2type")) switch
        {
            ("TABLE" or "VIEW", "INDEX") => permission | SqlPermission.ManageIndex,
            ("TABLE" or "VIEW", "TRIGGER") => permission | SqlPermission.Trigger,
            ("TABLE" or "VIEW" or "FUNCTION", "COLUMN") => permission,
            ("TABLE", "CONSTRAINT") => permission,
            ("PROCEDURE" or "FUNCTION", "PARAMETER") => permission,
            _ => SqlPermission.None
        };
    }
}
