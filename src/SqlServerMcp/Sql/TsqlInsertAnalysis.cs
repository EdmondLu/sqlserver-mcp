using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

internal sealed class TsqlInsertAnalysis
{
    private List<TsqlInsertShape> Inserts { get; } = [];

    public void Add(InsertSpecification node)
    {
        var sourceCounts = node.InsertSource switch
        {
            SelectInsertSource selectSource => ReadSelectColumnCounts(selectSource.Select).ToArray(),
            ValuesInsertSource valuesSource => valuesSource.RowValues
                .Select(row => row.ColumnValues.Count)
                .ToArray(),
            _ => []
        };
        Inserts.Add(new TsqlInsertShape(
            node.Columns.Count,
            sourceCounts,
            node.StartLine,
            node.StartColumn));
    }

    public IEnumerable<TsqlValidationDiagnostic> FindMismatches()
    {
        foreach (var insert in Inserts)
        {
            if (insert.TargetColumnCount <= 0 || insert.SourceColumnCounts.Length == 0)
            {
                continue;
            }

            foreach (var sourceCount in insert.SourceColumnCounts.Distinct())
            {
                if (sourceCount < 0)
                {
                    continue;
                }

                if (sourceCount == insert.TargetColumnCount)
                {
                    continue;
                }

                yield return new TsqlValidationDiagnostic(
                    "insert_column_count_mismatch",
                    "error",
                    $"INSERT target has {insert.TargetColumnCount} columns but source has {sourceCount}.",
                    insert.Line,
                    insert.Column,
                    null,
                    "Make the INSERT target column list and SELECT/VALUES projection counts equal.");
            }
        }
    }

    private static IEnumerable<int> ReadSelectColumnCounts(QueryExpression query)
    {
        switch (query)
        {
            case QuerySpecification specification:
                yield return specification.SelectElements.Any(element => element is SelectStarExpression)
                    ? -1
                    : specification.SelectElements.Count;
                break;
            case QueryParenthesisExpression parenthesis:
                foreach (var count in ReadSelectColumnCounts(parenthesis.QueryExpression))
                {
                    yield return count;
                }

                break;
            case BinaryQueryExpression binary:
                foreach (var count in ReadSelectColumnCounts(binary.FirstQueryExpression))
                {
                    yield return count;
                }

                foreach (var count in ReadSelectColumnCounts(binary.SecondQueryExpression))
                {
                    yield return count;
                }

                break;
        }
    }
}

internal sealed record TsqlInsertShape(
    int TargetColumnCount,
    int[] SourceColumnCounts,
    int Line,
    int Column);
