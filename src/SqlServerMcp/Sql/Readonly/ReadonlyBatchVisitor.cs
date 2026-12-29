using Microsoft.SqlServer.TransactSql.ScriptDom;
using static SqlServerMcp.Sql.ReadonlyTempTargets;

namespace SqlServerMcp.Sql;

internal sealed class ReadonlyBatchVisitor : TSqlFragmentVisitor
{
    private WithCtesAndXmlNamespaces? _currentWithCtes;

    public List<string> Errors { get; } = [];

    public override void Visit(TableReferenceWithAlias node)
    {
        if (node.Alias?.Value.StartsWith('#') == true)
            Errors.Add("Table aliases cannot shadow local #temp targets.");
        base.Visit(node);
    }

    public override void ExplicitVisit(CommonTableExpression node)
    {
        if (node.ExpressionName.Value.StartsWith('#'))
            Errors.Add("CTE names cannot shadow local #temp targets.");
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(UpdateStatement node)
    {
        var previousCtes = _currentWithCtes;
        _currentWithCtes = node.WithCtesAndXmlNamespaces;
        try
        {
            base.ExplicitVisit(node);
        }
        finally
        {
            _currentWithCtes = previousCtes;
        }
    }

    public override void ExplicitVisit(DeleteStatement node)
    {
        var previousCtes = _currentWithCtes;
        _currentWithCtes = node.WithCtesAndXmlNamespaces;
        try
        {
            base.ExplicitVisit(node);
        }
        finally
        {
            _currentWithCtes = previousCtes;
        }
    }

    public int StatementCount { get; private set; }

    public bool HasResultSet { get; private set; }

    public override void Visit(TSqlStatement node)
    {
        StatementCount++;
        if (node is not (DeclareVariableStatement
            or DeclareTableVariableStatement
            or IfStatement
            or BeginEndBlockStatement
            or DropTableStatement
            or TruncateTableStatement
            or PredicateSetStatement
            or SetVariableStatement
            or CreateTableStatement
            or CreateIndexStatement
            or InsertStatement
            or UpdateStatement
            or DeleteStatement
            or SelectStatement))
        {
            Errors.Add($"{node.GetType().Name} statements are not allowed in a read-only batch.");
        }

        base.Visit(node);
    }

    public override void ExplicitVisit(TruncateTableStatement node)
    {
        if (!IsTempObject(node.TableName))
        {
            Errors.Add("TRUNCATE TABLE is allowed only for local #temp tables.");
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(DropTableStatement node)
    {
        if (node.Objects.Count == 0 || !node.Objects.All(IsTempObject))
        {
            Errors.Add("DROP TABLE is allowed only for local #temp tables.");
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(PredicateSetStatement node)
    {
        const SetOptions allowed = SetOptions.NoCount | SetOptions.AnsiNulls | SetOptions.QuotedIdentifier
            | SetOptions.ArithAbort | SetOptions.ConcatNullYieldsNull | SetOptions.XactAbort;
        if (node.Options == SetOptions.None || (node.Options & ~allowed) != 0)
        {
            Errors.Add("Only SET NOCOUNT, ANSI_NULLS, QUOTED_IDENTIFIER, ARITHABORT, CONCAT_NULL_YIELDS_NULL and XACT_ABORT are allowed.");
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(CreateTableStatement node)
    {
        if (!IsTempObject(node.SchemaObjectName))
        {
            Errors.Add("CREATE TABLE is allowed only for local #temp tables.");
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(CreateIndexStatement node)
    {
        if (!IsTempObject(node.OnName))
        {
            Errors.Add("CREATE INDEX is allowed only on local #temp tables.");
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(InsertSpecification node)
    {
        if (!IsTempOrTableVariableTarget(node.Target))
        {
            Errors.Add("INSERT is allowed only when the target is a local #temp table or @table variable.");
        }

        if (node.InsertSource is not (SelectInsertSource or ValuesInsertSource))
        {
            Errors.Add($"{node.InsertSource.GetType().Name} is not an allowed INSERT source; INSERT EXEC and uncertain sources are rejected.");
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(UpdateSpecification node)
    {
        if (!IsTempWriteTarget(node.Target, node.FromClause, _currentWithCtes))
        {
            Errors.Add("UPDATE is allowed only when the target is a local #temp table or @table variable, directly or through one uniquely resolved top-level alias.");
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(DeleteSpecification node)
    {
        if (!IsTempWriteTarget(node.Target, node.FromClause, _currentWithCtes))
        {
            Errors.Add("DELETE is allowed only when the target is a local #temp table or @table variable, directly or through one uniquely resolved top-level alias.");
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(OutputIntoClause node)
    {
        if (!IsTempOrTableVariableTarget(node.IntoTable))
        {
            Errors.Add("OUTPUT INTO is allowed only when the target is a local #temp table or @table variable.");
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(SelectStatement node)
    {
        HasResultSet |= HasResultSetProjection(node);
        if (node.Into is not null && !IsTempObject(node.Into))
        {
            Errors.Add("SELECT INTO is allowed only for a local #temp table.");
        }

        base.ExplicitVisit(node);
    }

    private static bool HasResultSetProjection(SelectStatement selectStatement)
    {
        return selectStatement.Into is null && QueryReturnsRows(selectStatement.QueryExpression);
    }

    private static bool QueryReturnsRows(QueryExpression? expression)
    {
        return expression switch
        {
            QuerySpecification spec => spec.SelectElements.Count > 0
                && spec.SelectElements.Any(element => element is not SelectSetVariable),
            BinaryQueryExpression binary => QueryReturnsRows(binary.FirstQueryExpression)
                || QueryReturnsRows(binary.SecondQueryExpression),
            QueryParenthesisExpression paren => QueryReturnsRows(paren.QueryExpression),
            _ => false
        };
    }
}
