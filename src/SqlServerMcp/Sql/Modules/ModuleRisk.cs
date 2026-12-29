using System.Data;
using System.Text.RegularExpressions;
using static SqlServerMcp.Sql.ModuleDiff;
using static SqlServerMcp.Sql.ModuleSlices;

namespace SqlServerMcp.Sql;

internal static class ModuleRisk
{
    private static readonly Regex SqlIdentifierCandidateRegex = new(
        @"\[[^\]\r\n]+\]|[@#]?[\p{L}_][\p{L}\p{N}_$#@]*",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static readonly HashSet<string> SqlIdentifierKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ADD", "ALL", "ALTER", "AND", "AS", "ASC", "BEGIN", "BY", "CASE", "CATCH", "COMMIT", "CREATE",
        "CROSS", "DECLARE", "DELETE", "DESC", "DISTINCT", "DROP", "ELSE", "END", "EXEC", "EXECUTE", "EXISTS",
        "FROM", "FULL", "FUNCTION", "GROUP", "HAVING", "IF", "IN", "INNER", "INSERT", "INTO", "IS", "JOIN",
        "LEFT", "MERGE", "NOT", "NULL", "ON", "OR", "ORDER", "OUTER", "PROCEDURE", "RETURN", "RIGHT", "ROLLBACK",
        "SELECT", "SET", "TABLE", "THEN", "THROW", "TOP", "TRAN", "TRANSACTION", "TRIGGER", "TRUNCATE", "TRY",
        "UNION", "UPDATE", "VALUES", "VIEW", "WHEN", "WHERE", "WITH"
    };

    internal static ModuleDeploymentRisk BuildModuleDeploymentRisk(
        string databaseDefinition,
        string fileText,
        string differenceKind,
        ModuleFileDiff diff)
    {
        if (!differenceKind.Equals("body_changed", StringComparison.OrdinalIgnoreCase))
        {
            return new ModuleDeploymentRisk(
                "none",
                false,
                [],
                "No SQL body drift was detected.",
                diff.TotalHunkCount,
                diff.ReturnedHunkCount,
                diff.OmittedHunkCount,
                EmptyIdentifierSummary(),
                EmptyIdentifierSummary(),
                EmptyIdentifierSummary());
        }

        var databaseLines = SplitDefinitionLines(databaseDefinition);
        var fileLines = SplitDefinitionLines(fileText);
        var segments = BuildDiffChangeSegments(databaseLines, fileLines);
        var targetIdentifiers = ExtractChangedIdentifiers(databaseLines, segments, databaseSide: true);
        var localIdentifiers = ExtractChangedIdentifiers(fileLines, segments, databaseSide: false);
        var affectedIdentifiers = targetIdentifiers
            .Concat(localIdentifiers)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var targetOnlyIdentifiers = targetIdentifiers
            .Except(localIdentifiers, StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var localOnlyIdentifiers = localIdentifiers
            .Except(targetIdentifiers, StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var potentialRegression = diff.DatabaseChangedLineCount > 0;

        return new ModuleDeploymentRisk(
            "high",
            potentialRegression,
            potentialRegression
                ? ["TARGET_BODY_DRIFT", "TARGET_LOGIC_MAY_BE_OVERWRITTEN"]
                : ["LOCAL_BODY_DRIFT"],
            potentialRegression
                ? "The target contains changed body text that is not identical to the local file. Deploying the local file may overwrite target-only production logic; review every hunk before deployment."
                : "The local SQL body differs from the target and requires review before deployment.",
            diff.TotalHunkCount,
            diff.ReturnedHunkCount,
            diff.OmittedHunkCount,
            BuildIdentifierSummary(affectedIdentifiers),
            BuildIdentifierSummary(targetOnlyIdentifiers),
            BuildIdentifierSummary(localOnlyIdentifiers));
    }

    private static ModuleRiskIdentifierSummary EmptyIdentifierSummary() => new(0, 0, 0, []);

    private static ModuleRiskIdentifierSummary BuildIdentifierSummary(string[] identifiers)
    {
        const int maxReturnedIdentifiers = 200;
        var returned = identifiers.Take(maxReturnedIdentifiers).ToArray();
        return new ModuleRiskIdentifierSummary(
            identifiers.Length,
            returned.Length,
            identifiers.Length - returned.Length,
            returned);
    }

    private static string[] ExtractChangedIdentifiers(
        string[] lines,
        IReadOnlyList<DiffChangeSegment> segments,
        bool databaseSide)
    {
        var identifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in segments)
        {
            var startIndex = databaseSide ? segment.DatabaseStartIndex : segment.FileStartIndex;
            var endIndex = databaseSide ? segment.DatabaseEndIndex : segment.FileEndIndex;
            if (endIndex < startIndex)
            {
                continue;
            }

            for (var index = Math.Max(0, startIndex); index <= endIndex && index < lines.Length; index++)
            {
                foreach (Match match in SqlIdentifierCandidateRegex.Matches(lines[index]))
                {
                    var value = match.Value;
                    if (value.StartsWith('[') && value.EndsWith(']'))
                    {
                        value = value[1..^1].Replace("]]", "]", StringComparison.Ordinal);
                    }

                    if (value.Length > 0 && !SqlIdentifierKeywords.Contains(value))
                    {
                        identifiers.Add(value);
                    }
                }
            }
        }

        return identifiers.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
