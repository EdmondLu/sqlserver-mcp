using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using static SqlServerMcp.Sql.ReadonlyTableSources;

namespace SqlServerMcp.Sql;

internal sealed class GuardVisitor : TSqlFragmentVisitor
{
    private readonly SecurityOptions _security;
    private readonly bool _isRemote;
    private readonly Action<string>? _validateOpenQuery;
    private readonly ReadonlyReferenceChecker _references;
    private FromClause? _from;

    public GuardVisitor(
        SecurityOptions security, IReadOnlyCollection<string> allowedDatabases,
        bool isRemote,
        Action<string>? validateOpenQuery = null,
        string? currentDatabase = null, SqlPermission crossDatabasePermissions = SqlPermission.Select)
    {
        _security = security;
        _isRemote = isRemote;
        _validateOpenQuery = validateOpenQuery;
        _references = new ReadonlyReferenceChecker(
            security, allowedDatabases, isRemote, currentDatabase, crossDatabasePermissions, Errors);
    }

    public List<string> Errors { get; } = [];

    public string RejectionHint(string defaultHint) => _references.RejectionHint(defaultHint);

    public override void Visit(TableReference node)
    {
        // Every admitted source must expose its objects as SchemaObjectName children
        // or have a dedicated check below. Never treat an unknown rowset as local.
        switch (node)
        {
            case NamedTableReference or VariableTableReference or SchemaObjectFunctionTableReference
                or QueryDerivedTable or InlineDerivedTable or QualifiedJoin or UnqualifiedJoin
                or JoinParenthesisTableReference or OdbcQualifiedJoinTableReference
                or PivotedTableReference or UnpivotedTableReference
                or OpenJsonTableReference or OpenXmlTableReference or OpenQueryTableReference
                or ChangeTableChangesTableReference or ChangeTableVersionTableReference
                or FullTextTableReference or SemanticTableReference:
            case GlobalFunctionTableReference f when
                f.Name.Value.Equals("STRING_SPLIT", StringComparison.OrdinalIgnoreCase)
                || f.Name.Value.Equals("GENERATE_SERIES", StringComparison.OrdinalIgnoreCase):
            case VariableMethodCallTableReference { MethodName.Value: "nodes" }:
                break;
            case DataModificationTableReference:
                Errors.Add("Nested data modification is not allowed, including DML with OUTPUT as a table source.");
                break;
            case AdHocTableReference:
                RejectExternalDataSource("OPENDATASOURCE");
                break;
            case OpenRowsetTableReference or BulkOpenRowset or InternalOpenRowset or OpenRowsetCosmos:
                RejectExternalDataSource("OPENROWSET");
                break;
            default:
                Errors.Add($"Unsupported table source: {node.GetType().Name}.");
                break;
        }
        base.Visit(node);
    }

    public override void ExplicitVisit(SchemaObjectName node)
    {
        _references.ValidateIdentifier(node.Identifiers);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(UserDataTypeReference node)
    {
        // ScriptDom also classifies SQL Server's built-in sysname alias as a UDT.
        var ids = node.Name.Identifiers;
        if (ids.Count is not (1 or 2) ||
            !string.Equals(ids[^1].Value, "sysname", StringComparison.OrdinalIgnoreCase) ||
            (ids.Count == 2 && !string.Equals(ids[0].Value, "sys", StringComparison.OrdinalIgnoreCase)))
            Errors.Add("User-defined data types are not allowed.");
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(UserDefinedTypeCallTarget node) =>
        Errors.Add("User-defined type methods are not allowed.");

    public override void ExplicitVisit(UserDefinedTypePropertyAccess node) =>
        Errors.Add("User-defined type properties are not allowed.");

    public override void ExplicitVisit(PartitionFunctionCall node)
    {
        if (node.DatabaseName is { } database)
            _references.ValidateMultipartReference([database.Value, "$PARTITION", node.FunctionName.Value]);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(ColumnReferenceExpression node)
    {
        // The last component is the column, not part of its object qualifier.
        if (node.MultiPartIdentifier?.Identifiers is { Count: >= 4 } ids)
            _references.ValidateMultipartReference(ids.SkipLast(1).Select(i => i.Value).ToArray());
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(SelectStarExpression node)
    {
        if (node.Qualifier?.Identifiers is { Count: >= 3 } ids)
            _references.ValidateIdentifier(ids);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(PivotedTableReference node)
    {
        _references.ValidateIdentifier(node.AggregateFunctionIdentifier.Identifiers);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(QuerySpecification node)
    {
        var previous = _from;
        _from = node.FromClause;
        base.ExplicitVisit(node);
        _from = previous;
    }

    public override void ExplicitVisit(FunctionCall node)
    {
        if (node.CallTarget is MultiPartIdentifierCallTarget target &&
            target.MultiPartIdentifier.Identifiers is { Count: > 0 } ids)
        {
            // Only the standalone validator exempts scoped XML calls. V4 still checks the qualified name.
            var xmlColumn = !_isRemote && MatchesXmlColumnMethod(node, ids);
            if (_security.CrossDatabasePolicies is not null || !xmlColumn)
                _references.ValidateMultipartReference([.. ids.Select(i => i.Value), node.FunctionName.Value], xmlColumn);
        }
        else if (node.CallTarget is ExpressionCallTarget &&
                 node.FunctionName.Value is not ("value" or "query" or "exist"))
        {
            Errors.Add("Only read-only XML methods are supported on expressions.");
        }
        base.ExplicitVisit(node);
    }

    private bool MatchesXmlColumnMethod(FunctionCall call, IList<Identifier> ids)
    {
        if (_from is null ||
            call.FunctionName.Value is not ("value" or "query" or "exist") ||
            call.Parameters.Count != (call.FunctionName.Value == "value" ? 2 : 1) ||
            call.Parameters.Any(p => p is not StringLiteral))
            return false;

        return _from.TableReferences.SelectMany(EnumerateTopLevelTables).Any(source => ids.Count switch
        {
            2 => ExposedName(source) == ids[0].Value,
            3 => source is NamedTableReference { Alias: null } table &&
                table.SchemaObject.SchemaIdentifier?.Value == ids[0].Value &&
                table.SchemaObject.BaseIdentifier.Value == ids[1].Value,
            _ => false
        });
    }

    public override void ExplicitVisit(OpenQueryTableReference node)
    {
        // Validate each sibling source independently. A remote query cannot open another link.
        if (_isRemote || _validateOpenQuery is null)
        {
            Errors.Add("OPENQUERY is allowed only in a single local SELECT or WITH CTE query.");
            return;
        }
        // V4 always supplies a policy map, even when the link allow-list is empty.
        if ((_security.CrossDatabasePolicies is not null || _security.LinkedReadServers.Length != 0) &&
            !_security.LinkedReadServers.Contains(node.LinkedServer?.Value, StringComparer.Ordinal))
        {
            Errors.Add("OPENQUERY server is not in linkedReadServers.");
            return;
        }

        try
        {
            _validateOpenQuery(node.Query.Value);
        }
        catch (SqlMcpException ex)
        {
            var detail = string.IsNullOrWhiteSpace(ex.Detail) ? ex.Message : ex.Detail;
            Errors.Add($"OPENQUERY remote query is not allowed: {detail}");
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(NextValueForExpression node)
    {
        Errors.Add("NEXT VALUE FOR is not allowed because advancing a sequence has persistent side effects.");
        base.ExplicitVisit(node);
    }

    private void RejectExternalDataSource(string feature)
    {
        Errors.Add($"External data source feature '{feature}' is not allowed.");
    }
}
