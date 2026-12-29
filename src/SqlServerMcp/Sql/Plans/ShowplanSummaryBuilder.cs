using System.Data;
using System.Xml.Linq;
using static SqlServerMcp.Sql.ShowplanReader;
using static SqlServerMcp.Sql.ShowplanRiskAnalysis;

namespace SqlServerMcp.Sql;

internal static class ShowplanSummaryBuilder
{
    internal static string RemoveShowplanStatementText(string plan)
    {
        // StatementText would expose file contents in both the summary and the optional plan XML.
        var document = XDocument.Parse(plan);
        document.Descendants().Attributes().Where(a => a.Name.LocalName == "StatementText").Remove();
        return document.ToString(SaveOptions.DisableFormatting);
    }

    internal static ShowplanSummary SummarizeShowplanXml(IReadOnlyList<string> plans)
    {
        var statementCount = 0;
        var estimatedTotalSubtreeCost = 0m;
        var operators = new List<ShowplanOperatorSummary>();
        var missingIndexes = new List<ShowplanMissingIndex>();
        var warnings = new List<ShowplanWarningSummary>();
        var statements = new List<ShowplanStatementSummary>();
        var memoryGrants = new List<ShowplanMemoryGrantNode>();
        var parseErrors = new List<string>();
        var implicitConversionCount = 0;
        var columnSideImplicitConversionCount = 0;
        var seekPreservingImplicitConversionCount = 0;

        foreach (var plan in plans.Where(plan => !string.IsNullOrWhiteSpace(plan)))
        {
            XDocument document;
            try
            {
                document = XDocument.Parse(plan, LoadOptions.None);
            }
            catch (Exception ex) when (ex is System.Xml.XmlException or InvalidOperationException)
            {
                parseErrors.Add(ex.Message);
                continue;
            }

            if (document.Root is null)
            {
                parseErrors.Add("Showplan XML document has no root element.");
                continue;
            }

            var statementNodes = DescendantsByLocalName(document.Root, "StmtSimple").ToArray();
            statementCount += statementNodes.Length == 0 ? 1 : statementNodes.Length;
            foreach (var statement in statementNodes)
            {
                estimatedTotalSubtreeCost += ReadDecimalAttribute(statement, "StatementSubTreeCost") ?? 0m;
            }

            statements.AddRange(ReadShowplanStatements(document.Root, statements.Count + 1));
            memoryGrants.AddRange(DescendantsByLocalName(document.Root, "MemoryGrantInfo").Select(ReadShowplanMemoryGrant));
            var rootOperators = DescendantsByLocalName(document.Root, "RelOp")
                .Select(ReadShowplanOperator)
                .ToArray();
            operators.AddRange(rootOperators);
            missingIndexes.AddRange(ReadMissingIndexes(document.Root));
            warnings.AddRange(ReadShowplanWarnings(document.Root));
            var conversionCounts = ReadImplicitConversionCounts(document.Root);
            implicitConversionCount += conversionCounts.TotalCount;
            columnSideImplicitConversionCount += conversionCounts.ColumnSideCount;
            seekPreservingImplicitConversionCount += conversionCounts.SeekPreservingCount;
        }

        if (statementCount == 0 && parseErrors.Count == 0)
        {
            statementCount = plans.Count;
        }

        var counts = new ShowplanOperatorCounts(
            operators.Count(operatorSummary => IsScanOperator(operatorSummary.PhysicalOp)),
            operators.Count(operatorSummary => ContainsOperator(operatorSummary.PhysicalOp, "Key Lookup")),
            operators.Count(operatorSummary => ContainsOperator(operatorSummary.PhysicalOp, "Sort")),
            operators.Count(operatorSummary => ContainsOperator(operatorSummary.PhysicalOp, "Hash Match")),
            operators.Count(operatorSummary => ContainsOperator(operatorSummary.PhysicalOp, "Parallelism")),
            missingIndexes.Count,
            implicitConversionCount,
            columnSideImplicitConversionCount,
            seekPreservingImplicitConversionCount,
            warnings.Count);
        var warningCounts = BuildShowplanWarningCounts(warnings);
        var memoryGrantSummary = BuildShowplanMemoryGrantSummary(memoryGrants);

        return new ShowplanSummary(
            statementCount,
            estimatedTotalSubtreeCost,
            counts,
            BuildShowplanRisks(counts, warningCounts, memoryGrantSummary, statements),
            statements
                .OrderByDescending(statement => statement.EstimatedSubtreeCost ?? 0m)
                .ThenBy(statement => statement.Ordinal)
                .Take(10)
                .ToArray(),
            memoryGrantSummary,
            warningCounts,
            operators
                .Where(operatorSummary => operatorSummary.EstimatedSubtreeCost is not null)
                .OrderByDescending(operatorSummary => operatorSummary.EstimatedSubtreeCost)
                .ThenBy(operatorSummary => operatorSummary.NodeId)
                .Take(10)
                .ToArray(),
            missingIndexes
                .OrderByDescending(index => index.Impact)
                .Take(10)
                .ToArray(),
            warnings.Take(20).ToArray(),
            parseErrors.ToArray());
    }
}
