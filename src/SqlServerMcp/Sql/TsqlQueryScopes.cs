using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

internal sealed class TsqlQueryScopes
{
    public List<TsqlRawColumnReference> ColumnReferences { get; } = [];

    public HashSet<string> CteNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<TsqlCteProjection> CteProjections { get; } = [];

    public List<TsqlQueryScope> Scopes { get; } = [];

    public List<TsqlTableSource> TableSources { get; } = [];

    private HashSet<int> AliasOnlyModificationTargetOffsets { get; } = [];

    public bool IsAliasOnlyTarget(NamedTableReference node) => AliasOnlyModificationTargetOffsets.Contains(node.StartOffset);

    public void AddScope(TSqlFragment node)
    {
        Scopes.Add(new TsqlQueryScope(
            node.StartOffset,
            node.StartOffset + node.FragmentLength));
    }

    public void AddModificationScope(UpdateDeleteSpecificationBase node)
    {
        AddScope(node);
        if (node.FromClause is not null
            && node.Target is NamedTableReference target
            && target.SchemaObject.Identifiers.Count == 1)
        {
            AliasOnlyModificationTargetOffsets.Add(target.StartOffset);
        }
    }

    public void AddColumn(ColumnReferenceExpression node)
    {
        var identifiers = node.MultiPartIdentifier?.Identifiers
            .Select(identifier => identifier.Value)
            .ToArray() ?? [];
        if (identifiers.Length > 0 && identifiers[^1] != "*")
        {
            ColumnReferences.Add(new TsqlRawColumnReference(
                identifiers,
                node.StartLine,
                node.StartColumn,
                node.StartOffset));
        }
    }

    public void AddCte(CommonTableExpression node)
    {
        CteNames.Add(node.ExpressionName.Value);
        var explicitColumns = node.Columns.Select(column => column.Value).ToArray();
        CteProjections.Add(new TsqlCteProjection(
            node.ExpressionName.Value,
            node.StartOffset,
            explicitColumns.Length > 0
                ? new TsqlProjection(explicitColumns.ToHashSet(StringComparer.OrdinalIgnoreCase), true)
                : ReadQueryProjection(node.QueryExpression)));
    }

    public void AddSource(NamedTableReference node, string name, TsqlObjectReference? reference)
    {
        TableSources.Add(new TsqlTableSource(
            node.Alias?.Value ?? name,
            name,
            reference,
            node.StartOffset,
            "database_object",
            null,
            false));
    }

    public void AddSource(VariableTableReference node)
    {
        var name = node.Variable.Name;
        TableSources.Add(new TsqlTableSource(
            node.Alias?.Value ?? name,
            name,
            null,
            node.StartOffset,
            "table_variable",
            null,
            false));
    }

    public void AddSource(QueryDerivedTable node)
    {
        var projection = node.Columns.Count > 0
            ? new TsqlProjection(
                node.Columns.Select(column => column.Value).ToHashSet(StringComparer.OrdinalIgnoreCase),
                true)
            : ReadQueryProjection(node.QueryExpression);
        AddProjectedTableSource(node.Alias, node.StartOffset, "derived_table", projection);
    }

    public void AddSource(InlineDerivedTable node)
    {
        var explicitColumns = node.Columns.Select(column => column.Value).ToArray();
        var projection = explicitColumns.Length > 0
            ? new TsqlProjection(explicitColumns.ToHashSet(StringComparer.OrdinalIgnoreCase), true)
            : new TsqlProjection(new HashSet<string>(StringComparer.OrdinalIgnoreCase), false);
        AddProjectedTableSource(node.Alias, node.StartOffset, "derived_table", projection);
    }

    private void AddProjectedTableSource(
        Identifier? alias,
        int startOffset,
        string sourceKind,
        TsqlProjection projection)
    {
        if (alias is null || string.IsNullOrWhiteSpace(alias.Value))
        {
            return;
        }

        TableSources.Add(new TsqlTableSource(
            alias.Value,
            alias.Value,
            null,
            startOffset,
            sourceKind,
            projection.Columns,
            projection.Complete));
    }

    private static TsqlProjection ReadQueryProjection(QueryExpression queryExpression)
    {
        return queryExpression switch
        {
            QuerySpecification specification => ReadSelectProjection(specification),
            BinaryQueryExpression binary => ReadQueryProjection(binary.FirstQueryExpression),
            QueryParenthesisExpression parenthesis => ReadQueryProjection(parenthesis.QueryExpression),
            _ => new TsqlProjection(new HashSet<string>(StringComparer.OrdinalIgnoreCase), false)
        };
    }

    private static TsqlProjection ReadSelectProjection(QuerySpecification specification)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var complete = true;
        foreach (var element in specification.SelectElements)
        {
            if (element is not SelectScalarExpression scalar)
            {
                complete = false;
                continue;
            }

            var name = scalar.ColumnName?.Value;
            if (string.IsNullOrWhiteSpace(name)
                && scalar.Expression is ColumnReferenceExpression columnReference)
            {
                name = columnReference.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value;
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                complete = false;
                continue;
            }

            columns.Add(name);
        }

        return new TsqlProjection(columns, complete);
    }
}

internal sealed record TsqlRawColumnReference(
    string[] Identifiers,
    int Line,
    int Column,
    int StartOffset);

internal sealed record TsqlQueryScope(int StartOffset, int EndOffset)
{
    public int Length => EndOffset - StartOffset;

    public bool Contains(int offset)
    {
        return offset >= StartOffset && offset < EndOffset;
    }
}

internal sealed record TsqlTableSource(
    string Qualifier,
    string ObjectName,
    TsqlObjectReference? Reference,
    int StartOffset,
    string SourceKind,
    IReadOnlySet<string>? Columns,
    bool ProjectionComplete);

internal sealed record TsqlProjection(
    IReadOnlySet<string> Columns,
    bool Complete);

internal sealed record TsqlCteProjection(
    string Name,
    int StartOffset,
    TsqlProjection Projection);
