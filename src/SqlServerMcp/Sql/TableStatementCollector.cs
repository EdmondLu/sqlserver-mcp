using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

internal sealed class TableStatementCollector : TSqlFragmentVisitor
{
    public List<CreateTableStatement> CreateTables { get; } = [];

    public List<TableOperation> Operations { get; } = [];

    public List<ExecuteStatement> ExecuteStatements { get; } = [];

    public List<UseStatement> CatalogChanges { get; } = [];

    public override void ExplicitVisit(UseStatement node) => CatalogChanges.Add(node);

    public override void ExplicitVisit(CreateTableStatement node)
    {
        CreateTables.Add(node);
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(AlterTableAddTableElementStatement node)
    {
        Operations.Add(new(node, node.SchemaObjectName));
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(AlterTableAlterColumnStatement node)
    {
        Operations.Add(new(node, node.SchemaObjectName));
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(AlterTableDropTableElementStatement node)
    {
        Operations.Add(new(node, node.SchemaObjectName));
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(CreateIndexStatement node)
    {
        Operations.Add(new(node, node.OnName));
        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(DropIndexStatement node)
    {
        foreach (var clause in node.DropIndexClauses)
        {
            if (clause is DropIndexClause dropIndex)
            {
                Operations.Add(new(dropIndex, dropIndex.Object));
            }
        }

        base.ExplicitVisit(node);
    }

    public override void ExplicitVisit(ExecuteStatement node)
    {
        ExecuteStatements.Add(node);
        base.ExplicitVisit(node);
    }
}

internal sealed record TableOperation(TSqlFragment Fragment, SchemaObjectName? Target);
