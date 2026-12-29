using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;

namespace SqlServerMcp.Sql;

internal sealed class DdlDeploymentPolicy(DatabasePolicy policy)
{
    internal bool HasTableDeployment => policy.HasTableDeployment;

    internal bool Authorized(TSqlStatement statement, List<DdlRejection> rejections) =>
        Authorized(statement, RequiredOperation(statement), rejections);

    // Deployment syntax and database permissions are separate checks. Never descend
    // into a module body to infer authority to call it. IF children re-enter this check.
    internal bool Authorized(TSqlStatement statement, SqlPermission required, List<DdlRejection> rejections)
    {
        if (policy.Has(required)) return true;
        var missing = DatabasePolicy.Names.Where(pair => (pair.Value & required) != 0 && !policy.Has(pair.Value))
            .Select(pair => pair.Key);
        rejections.Add(new DdlRejection(statement.StartLine, statement.StartColumn,
            $"Deployment profile lacks {string.Join(", ", missing)}."));
        return false;
    }

    private static SqlPermission RequiredOperation(TSqlStatement statement) => statement switch
    {
        ProcedureStatementBody or DropProcedureStatement => SqlPermission.Procedure,
        FunctionStatementBody or DropFunctionStatement => SqlPermission.Function,
        ViewStatementBody or DropViewStatement => SqlPermission.View,
        TriggerStatementBody or DropTriggerStatement => SqlPermission.Trigger,
        CreateTypeTableStatement or DropTypeStatement => SqlPermission.TableType,
        CreateTableStatement => SqlPermission.CreateTable,
        AlterTableTriggerModificationStatement => SqlPermission.AlterTable | SqlPermission.Trigger,
        AlterTableStatement => SqlPermission.AlterTable,
        DropIndexStatement => SqlPermission.DropIndex,
        AlterIndexStatement { AlterIndexType: AlterIndexType.Disable } => SqlPermission.ManageIndex | SqlPermission.DropIndex,
        CreateIndexStatement create when create.IndexOptions.OfType<IndexStateOption>().Any(option =>
            option.OptionKind == IndexOptionKind.DropExisting && option.OptionState == OptionState.On)
            => SqlPermission.ManageIndex | SqlPermission.DropIndex,
        CreateIndexStatement or AlterIndexStatement => SqlPermission.ManageIndex,
        // SET, conditional guards and the allowed metadata procedures have their own checks.
        _ => SqlPermission.None
    };

    internal bool IsPermittedSchema(string schema) =>
        policy.AllowedSchemas.Contains(schema, StringComparer.Ordinal);

    internal DdlTargetIdentity? ResolveTargetObject(
        SchemaObjectName? name,
        DdlTargetKind kind,
        TSqlFragment node,
        List<DdlRejection> rejections)
    {
        if (name is null || name.Identifiers.Count == 0 || name.BaseIdentifier is null)
        {
            rejections.Add(new DdlRejection(node.StartLine, node.StartColumn, "Target object name is missing."));
            return null;
        }

        if (name.ServerIdentifier is not null || name.DatabaseIdentifier is not null || name.Identifiers.Count > 2)
        {
            var fullText = string.Join(".", name.Identifiers.Select(id => id.Value));
            rejections.Add(new DdlRejection(
                name.StartLine,
                name.StartColumn,
                $"Cross-database or server-qualified target '{fullText}' is not allowed; use schema.object and specify target 'database' explicitly."));
            return null;
        }

        // The login's default schema may differ from the configured schema.
        var schema = name.SchemaIdentifier?.Value;
        if (string.IsNullOrWhiteSpace(schema))
        {
            rejections.Add(new DdlRejection(node.StartLine, node.StartColumn,
                "Use an explicit schema.object deployment target."));
            return null;
        }
        var baseName = name.BaseIdentifier.Value;
        if (baseName.StartsWith("#", StringComparison.Ordinal))
        {
            rejections.Add(new DdlRejection(
                name.StartLine,
                name.StartColumn,
                $"Top-level temporary object '{baseName}' is not allowed in deploy_tsql_script."));
            return null;
        }

        if (!IsPermittedSchema(schema))
        {
            // V4 folds case only in the displayed list. Authorization uses exact names.
            var schemas = policy.AllowedSchemas.Distinct(StringComparer.OrdinalIgnoreCase);
            rejections.Add(new DdlRejection(
                name.StartLine,
                name.StartColumn,
                $"Target schema '{schema}' is not in deployment.allowedSchemas ({string.Join(", ", schemas)})."));
            return null;
        }

        return new DdlTargetIdentity(kind, schema, baseName);
    }

    internal (string Schema, string Name)? ParseViewLiteral(
        string rawName,
        TSqlFragment node,
        List<DdlRejection> rejections)
    {
        var parts = rawName
            .Split('.', StringSplitOptions.TrimEntries)
            .Select(MetadataIdentifier.NormalizeIdentifier)
            .ToArray();
        if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace))
        {
            rejections.Add(new DdlRejection(
                node.StartLine,
                node.StartColumn,
                "Object literal for sp_refreshview must be schema.view with no empty parts."));
            return null;
        }

        var schema = parts[0];
        if (!IsPermittedSchema(schema))
        {
            rejections.Add(new DdlRejection(
                node.StartLine,
                node.StartColumn,
                $"Target schema '{schema}' is not in deployment.allowedSchemas."));
            return null;
        }

        return (schema, parts[1]);
    }
}
