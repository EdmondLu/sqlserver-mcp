using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;

namespace SqlServerMcp.Sql;

internal sealed class DdlDeploymentPolicy
{
    private readonly SqlServerMcpOptions _options;
    private readonly string _defaultSchema;

    internal DdlDeploymentPolicy(SqlServerMcpOptions options)
    {
        _options = options;
        _defaultSchema = ResolveDefaultSchema();
    }

    internal bool AllowAdditiveTableDdl => _options.Deployment.AllowAdditiveTableDdl;

    internal bool Authorized(TSqlStatement statement, List<DdlRejection> rejections) =>
        Authorized(statement, RequiredOperation(statement), rejections);

    // Deployment syntax and database permissions are separate checks. Never descend
    // into a module body to infer authority to call it. IF children re-enter this check.
    internal bool Authorized(TSqlStatement statement, SqlPermission required, List<DdlRejection> rejections)
    {
        if (_options.Policy is not { } policy || policy.Has(required)) return true;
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
        _options.Policy?.AllowedSchemas.Contains(schema, StringComparer.Ordinal) ?? _options.Deployment.IsSchemaAllowed(schema);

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
        if (_options.Policy != null && string.IsNullOrWhiteSpace(name.SchemaIdentifier?.Value))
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

        var schema = string.IsNullOrWhiteSpace(name.SchemaIdentifier?.Value)
            ? _defaultSchema
            : name.SchemaIdentifier!.Value;
        if (!IsPermittedSchema(schema))
        {
            rejections.Add(new DdlRejection(
                name.StartLine,
                name.StartColumn,
                $"Target schema '{schema}' is not in deployment.allowedSchemas ({string.Join(", ", _options.Deployment.AllowedSchemas)})."));
            return null;
        }

        return new DdlTargetIdentity(kind, schema, baseName);
    }

    internal (string Schema, string Name)? ParseOneOrTwoPartLiteral(
        string rawName,
        TSqlFragment node,
        List<DdlRejection> rejections)
    {
        var parts = rawName
            .Split('.', StringSplitOptions.TrimEntries)
            .Select(SqlServerMcpOptions.NormalizeIdentifier)
            .ToArray();
        if (parts.Length > 2 || parts.Any(string.IsNullOrWhiteSpace) || (_options.Policy != null && parts.Length != 2))
        {
            rejections.Add(new DdlRejection(
                node.StartLine,
                node.StartColumn,
                _options.Policy is null
                    ? "Object literal must be a view name or schema.view with no empty parts."
                    : "Object literal for sp_refreshview must be schema.view with no empty parts."));
            return null;
        }

        var schema = parts.Length == 2 ? parts[0] : _defaultSchema;
        var name = parts[^1];
        if (!IsPermittedSchema(schema))
        {
            rejections.Add(new DdlRejection(
                node.StartLine,
                node.StartColumn,
                $"Target schema '{schema}' is not in deployment.allowedSchemas."));
            return null;
        }

        return (schema, name);
    }

    private string ResolveDefaultSchema()
    {
        var schemas = _options.Deployment.AllowedSchemas;
        if (schemas.Any(s => s.Equals("dbo", StringComparison.OrdinalIgnoreCase)))
        {
            return "dbo";
        }

        return schemas.Length > 0 ? schemas[0] : "dbo";
    }
}
