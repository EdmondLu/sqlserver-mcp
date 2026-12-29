using System.Data;
using System.Xml.Linq;

namespace SqlServerMcp.Sql;

internal static class ShowplanReader
{
    internal static IEnumerable<ShowplanStatementSummary> ReadShowplanStatements(XElement root, int startingOrdinal)
    {
        var ordinal = startingOrdinal;
        foreach (var statement in DescendantsByLocalName(root, "StmtSimple"))
        {
            yield return new ShowplanStatementSummary(
                ordinal++,
                TruncateShowplanText(ReadAttribute(statement, "StatementText"), 500),
                ReadAttribute(statement, "StatementType"),
                ReadDecimalAttribute(statement, "StatementSubTreeCost"),
                ReadDecimalAttribute(statement, "StatementEstRows"),
                ReadAttribute(statement, "StatementOptmLevel"),
                ReadAttribute(statement, "StatementOptmEarlyAbortReason"),
                ReadAttribute(statement, "NonParallelPlanReason"),
                ReadAttribute(statement, "CardinalityEstimationModelVersion"));
        }
    }

    internal static ShowplanImplicitConversionCounts ReadImplicitConversionCounts(XElement root)
    {
        var planAffectingCount = DescendantsByLocalName(root, "PlanAffectingConvert").Count();
        var convertNodes = DescendantsByLocalName(root, "Convert")
            .Where(element =>
                string.Equals(ReadAttribute(element, "Implicit"), "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ReadAttribute(element, "Implicit"), "true", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        XElement[] conversionNodes;
        if (convertNodes.Length > 0)
        {
            conversionNodes = convertNodes;
        }
        else
        {
            conversionNodes = DescendantsByLocalName(root, "ScalarOperator")
                .Where(element => (ReadAttribute(element, "ScalarString") ?? string.Empty)
                    .Contains("CONVERT_IMPLICIT", StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }

        var columnSideCount = conversionNodes.Count(HasTableBackedColumnReference);
        var seekPreservingCount = conversionNodes.Count(element =>
            !HasTableBackedColumnReference(element)
            && element.Ancestors()
                .Where(ancestor => ancestor.Name.LocalName.Equals("RelOp", StringComparison.Ordinal))
                .Select(ancestor => ReadAttribute(ancestor, "PhysicalOp"))
                .Any(physicalOp => ContainsOperator(physicalOp, "Seek")));
        return new ShowplanImplicitConversionCounts(
            Math.Max(planAffectingCount, conversionNodes.Length),
            columnSideCount,
            seekPreservingCount);
    }

    private static bool HasTableBackedColumnReference(XElement element)
    {
        return element.Descendants()
            .Where(descendant => descendant.Name.LocalName.Equals("ColumnReference", StringComparison.Ordinal))
            .Any(column =>
                !string.IsNullOrWhiteSpace(ReadAttribute(column, "Table"))
                || !string.IsNullOrWhiteSpace(ReadAttribute(column, "Schema"))
                || !string.IsNullOrWhiteSpace(ReadAttribute(column, "Database")));
    }

    internal static ShowplanMemoryGrantNode ReadShowplanMemoryGrant(XElement element)
    {
        return new ShowplanMemoryGrantNode(
            ReadLongAttribute(element, "SerialRequiredMemory"),
            ReadLongAttribute(element, "SerialDesiredMemory"),
            ReadLongAttribute(element, "RequiredMemory"),
            ReadLongAttribute(element, "DesiredMemory"),
            ReadLongAttribute(element, "RequestedMemory"),
            ReadLongAttribute(element, "GrantedMemory"),
            ReadLongAttribute(element, "MaxUsedMemory"),
            ReadAttribute(element, "IsMemoryGrantFeedbackAdjusted"));
    }

    internal static ShowplanMemoryGrantSummary BuildShowplanMemoryGrantSummary(
        IReadOnlyList<ShowplanMemoryGrantNode> grants)
    {
        return new ShowplanMemoryGrantSummary(
            grants.Count,
            MaxOrNull(grants.Select(grant => grant.SerialRequiredMemoryKb)),
            MaxOrNull(grants.Select(grant => grant.SerialDesiredMemoryKb)),
            MaxOrNull(grants.Select(grant => grant.RequiredMemoryKb)),
            MaxOrNull(grants.Select(grant => grant.DesiredMemoryKb)),
            MaxOrNull(grants.Select(grant => grant.RequestedMemoryKb)),
            MaxOrNull(grants.Select(grant => grant.GrantedMemoryKb)),
            MaxOrNull(grants.Select(grant => grant.MaxUsedMemoryKb)),
            grants
                .Select(grant => grant.IsMemoryGrantFeedbackAdjusted)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray());
    }

    internal static ShowplanWarningCounts BuildShowplanWarningCounts(IReadOnlyList<ShowplanWarningSummary> warnings)
    {
        return new ShowplanWarningCounts(
            warnings.Sum(warning => CountWarningDetails(warning, "SpillToTempDb")),
            warnings.Sum(warning => CountWarningDetails(warning, "PlanAffectingConvert")),
            warnings.Sum(warning => CountWarningDetails(warning, "ColumnsWithNoStatistics")),
            warnings.Sum(warning => warning.Details.Count(detail => detail.Contains("NoJoinPredicate", StringComparison.OrdinalIgnoreCase))));
    }

    private static int CountWarningDetails(ShowplanWarningSummary warning, string token)
    {
        return warning.Details.Count(detail => detail.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    private static long? MaxOrNull(IEnumerable<long?> values)
    {
        var present = values.Where(value => value is not null).Select(value => value!.Value).ToArray();
        return present.Length == 0 ? null : present.Max();
    }

    private static string? TruncateShowplanText(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        return text.Length <= maxLength
            ? text
            : string.Concat(text.AsSpan(0, maxLength), "...<truncated>");
    }

    internal static ShowplanOperatorSummary ReadShowplanOperator(XElement element)
    {
        var objectRef = ReadShowplanObject(element);
        return new ShowplanOperatorSummary(
            ReadIntAttribute(element, "NodeId"),
            ReadAttribute(element, "PhysicalOp"),
            ReadAttribute(element, "LogicalOp"),
            ReadDecimalAttribute(element, "EstimatedTotalSubtreeCost"),
            ReadDecimalAttribute(element, "EstimateRows"),
            objectRef);
    }

    private static ShowplanObjectReference? ReadShowplanObject(XElement element)
    {
        var objectElement = DescendantsByLocalName(element, "Object").FirstOrDefault();
        if (objectElement is null)
        {
            return null;
        }

        var database = ReadAttribute(objectElement, "Database");
        var schema = ReadAttribute(objectElement, "Schema");
        var table = ReadAttribute(objectElement, "Table");
        var index = ReadAttribute(objectElement, "Index");
        return database is null && schema is null && table is null && index is null
            ? null
            : new ShowplanObjectReference(database, schema, table, index);
    }

    internal static IEnumerable<ShowplanMissingIndex> ReadMissingIndexes(XElement root)
    {
        foreach (var missingIndex in DescendantsByLocalName(root, "MissingIndex"))
        {
            var group = missingIndex.Ancestors()
                .FirstOrDefault(element => element.Name.LocalName.Equals("MissingIndexGroup", StringComparison.Ordinal));
            yield return new ShowplanMissingIndex(
                ReadAttribute(missingIndex, "Database"),
                ReadAttribute(missingIndex, "Schema"),
                ReadAttribute(missingIndex, "Table"),
                group is null ? null : ReadDecimalAttribute(group, "Impact"),
                ReadMissingIndexColumns(missingIndex, "EQUALITY"),
                ReadMissingIndexColumns(missingIndex, "INEQUALITY"),
                ReadMissingIndexColumns(missingIndex, "INCLUDE"));
        }
    }

    private static string[] ReadMissingIndexColumns(XElement missingIndex, string usage)
    {
        return DescendantsByLocalName(missingIndex, "ColumnGroup")
            .Where(group => string.Equals(ReadAttribute(group, "Usage"), usage, StringComparison.OrdinalIgnoreCase))
            .SelectMany(group => DescendantsByLocalName(group, "Column"))
            .Select(column => ReadAttribute(column, "Name"))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static IEnumerable<ShowplanWarningSummary> ReadShowplanWarnings(XElement root)
    {
        foreach (var warning in DescendantsByLocalName(root, "Warnings"))
        {
            var details = new List<string>();
            details.AddRange(warning.Attributes()
                .Where(attribute => !string.IsNullOrWhiteSpace(attribute.Value))
                .Select(attribute => $"{attribute.Name.LocalName}={attribute.Value}"));

            details.AddRange(warning.Descendants()
                .Where(element => element.Name.LocalName is "PlanAffectingConvert" or "SpillToTempDb" or "ColumnsWithNoStatistics")
                .Select(ReadWarningDetail));

            var relOp = warning.Ancestors()
                .FirstOrDefault(element => element.Name.LocalName.Equals("RelOp", StringComparison.Ordinal));
            yield return new ShowplanWarningSummary(
                relOp is null ? null : ReadIntAttribute(relOp, "NodeId"),
                relOp is null ? null : ReadAttribute(relOp, "PhysicalOp"),
                details.Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToArray());
        }
    }

    private static string ReadWarningDetail(XElement element)
    {
        var attributes = string.Join(
            ", ",
            element.Attributes()
                .Where(attribute => !string.IsNullOrWhiteSpace(attribute.Value))
                .Select(attribute => $"{attribute.Name.LocalName}={attribute.Value}"));
        return string.IsNullOrWhiteSpace(attributes)
            ? element.Name.LocalName
            : $"{element.Name.LocalName}: {attributes}";
    }

    internal static IEnumerable<XElement> DescendantsByLocalName(XContainer root, string localName)
    {
        return root.Descendants()
            .Where(element => element.Name.LocalName.Equals(localName, StringComparison.Ordinal));
    }

    private static string? ReadAttribute(XElement element, string attributeName)
    {
        return element.Attributes()
            .FirstOrDefault(attribute => attribute.Name.LocalName.Equals(attributeName, StringComparison.Ordinal))
            ?.Value;
    }

    private static int? ReadIntAttribute(XElement element, string attributeName)
    {
        return int.TryParse(
            ReadAttribute(element, attributeName),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var value)
            ? value
            : null;
    }

    internal static decimal? ReadDecimalAttribute(XElement element, string attributeName)
    {
        return decimal.TryParse(
            ReadAttribute(element, attributeName),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out var value)
            ? value
            : null;
    }

    private static long? ReadLongAttribute(XElement element, string attributeName)
    {
        return long.TryParse(
            ReadAttribute(element, attributeName),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var value)
            ? value
            : null;
    }

    internal static bool IsScanOperator(string? physicalOp)
    {
        return ContainsOperator(physicalOp, "Scan")
               && !ContainsOperator(physicalOp, "Constant Scan");
    }

    internal static bool ContainsOperator(string? physicalOp, string token)
    {
        return physicalOp?.Contains(token, StringComparison.OrdinalIgnoreCase) == true;
    }
}
