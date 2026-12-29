using System.Globalization;
using static SqlServerMcp.Core.SqlText;
using static SqlServerMcp.Sql.MetadataPatterns;
using static SqlServerMcp.Sql.ModuleDiff;
using static SqlServerMcp.Sql.ModuleRisk;
using static SqlServerMcp.Sql.ModuleSlices;
using static SqlServerMcp.Sql.ModuleText;

namespace SqlServerMcp.Sql;

internal static class ModuleComparison
{
    internal const long MaxCompareFileBytes = SqlFileTextDecoder.MaxCompareFileBytes;

    private static readonly string[] ModuleCompareNextActions =
    [
        "If the result differs, deploy the local SQL file to the target database or inspect the diff before changing the database.",
        "To confirm the intended source, list candidates using compare_local_to_db with an absolute root and project filters."
    ];

    internal static FileInfo GetReadableCompareFile(string filePath) => SqlFileTextDecoder.GetReadableCompareFile(filePath);

    internal static ModuleFileComparisonResult BuildModuleFileComparison(
        ModuleDefinitionInfo module, FileInfo file, string fileText, DiffOutputOptions diffOptions)
    {
        var dbNormalized = NormalizeTextForComparison(module.Definition);
        var fileNormalized = NormalizeTextForComparison(fileText);
        var dbSqlNormalized = NormalizeSqlModuleTextForComparison(module.Definition);
        var fileSqlNormalized = NormalizeSqlModuleTextForComparison(fileText);
        var databaseTokensWithComments = NormalizeSqlModuleTokens(module.Definition, includeComments: true);
        var fileTokensWithComments = NormalizeSqlModuleTokens(fileText, includeComments: true);
        var databaseSemanticTokens = NormalizeSqlModuleTokens(module.Definition, includeComments: false);
        var fileSemanticTokens = NormalizeSqlModuleTokens(fileText, includeComments: false);
        var diff = BuildLineDiff(module.Definition, fileText, diffOptions);
        var exactMatch = string.Equals(module.Definition, fileText, StringComparison.Ordinal);
        var normalizedMatch = string.Equals(dbNormalized, fileNormalized, StringComparison.Ordinal);
        var bodyMatch = string.Equals(dbSqlNormalized, fileSqlNormalized, StringComparison.Ordinal);
        var formatAndCommentMatch = string.Equals(
            databaseTokensWithComments,
            fileTokensWithComments,
            StringComparison.Ordinal);
        var semanticMatch = string.Equals(
            databaseSemanticTokens,
            fileSemanticTokens,
            StringComparison.Ordinal);
        var sqlNormalizedMatch = bodyMatch;
        var differenceKind = ClassifyModuleFileDifference(
            exactMatch,
            bodyMatch,
            semanticMatch,
            formatAndCommentMatch);
        var deploymentRisk = BuildModuleDeploymentRisk(
            module.Definition,
            fileText,
            differenceKind,
            diff);
        var ignoredWrapperDifferences = DetectIgnoredWrapperDifferences(module.Definition, fileText);
        var firstBodyDifference = FindFirstBodyDifference(module.Definition, fileText);
        var changedLineSummary = BuildChangedLineSummary(diff);
        var summary = BuildModuleFileComparisonSummary(
            file,
            diff,
            changedLineSummary,
            exactMatch,
            normalizedMatch,
            bodyMatch,
            semanticMatch,
            differenceKind,
            firstBodyDifference);
        var nextActions = BuildModuleCompareNextActions(firstBodyDifference, diff);

        return new ModuleFileComparisonResult(
            module.Schema,
            module.Name,
            module.Type,
            module.TypeDesc,
            new ModuleCompareDatabaseInfo(
                module.CreateDate,
                module.ModifyDate,
                module.Definition.Length,
                SplitDefinitionLines(module.Definition).Length,
                ComputeSha256Hex(module.Definition),
                ComputeSha256Hex(dbNormalized),
                ComputeSha256Hex(dbSqlNormalized)),
            new ModuleCompareFileInfo(
                file.FullName,
                file.Length,
                file.LastWriteTime,
                fileText.Length,
                SplitDefinitionLines(fileText).Length,
                ComputeSha256Hex(fileText),
                ComputeSha256Hex(fileNormalized),
                ComputeSha256Hex(fileSqlNormalized)),
            exactMatch,
            normalizedMatch,
            sqlNormalizedMatch,
            bodyMatch,
            semanticMatch,
            differenceKind,
            deploymentRisk,
            ignoredWrapperDifferences,
            firstBodyDifference,
            changedLineSummary,
            summary,
            diff,
            nextActions);
    }

    internal static string[] BuildModuleCompareNextActions(ModuleBodyDifference? firstBodyDifference, ModuleFileDiff diff)
    {
        var nextActions = new List<string>();
        if (firstBodyDifference is not null)
        {
            nextActions.Add(
                $"Inspect first SQL body difference at database line {FormatNullableInt(firstBodyDifference.DatabaseLine)} and local file line {FormatNullableInt(firstBodyDifference.FileLine)}.");
        }

        nextActions.AddRange(ModuleCompareNextActions);
        if (!diff.Equal && diff.Mode == "summary")
        {
            nextActions.Add("Use diffMode=compact to include surrounding line text for changed hunks.");
        }

        return nextActions.ToArray();
    }

    internal static string ClassifyModuleFileDifference(
        bool exactMatch,
        bool bodyMatch,
        bool semanticMatch,
        bool formatAndCommentMatch)
    {
        if (exactMatch)
        {
            return "exact_match";
        }

        if (bodyMatch)
        {
            return "wrapper_only";
        }

        if (semanticMatch && formatAndCommentMatch)
        {
            return "format_only";
        }

        if (semanticMatch)
        {
            return "comment_only";
        }

        return "body_changed";
    }

    private static string[] DetectIgnoredWrapperDifferences(string databaseDefinition, string fileText)
    {
        var differences = new List<string>();
        var databaseLines = SplitDefinitionLines(databaseDefinition);
        var fileLines = SplitDefinitionLines(fileText);

        if (databaseLines.Any(line => SqlSessionSetRegex.IsMatch(line))
            || fileLines.Any(line => SqlSessionSetRegex.IsMatch(line)))
        {
            differences.Add("session_set_options");
        }

        if (databaseLines.Any(line => SqlBatchSeparatorRegex.IsMatch(line))
            || fileLines.Any(line => SqlBatchSeparatorRegex.IsMatch(line)))
        {
            differences.Add("batch_separator_go");
        }

        var databaseCreate = databaseLines.FirstOrDefault(line => SqlModuleCreateRegex.IsMatch(line));
        var fileCreate = fileLines.FirstOrDefault(line => SqlModuleCreateRegex.IsMatch(line));
        if (databaseCreate is not null
            && fileCreate is not null
            && !string.Equals(databaseCreate.Trim(), fileCreate.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                NormalizeSqlModuleTextForComparison(databaseCreate),
                NormalizeSqlModuleTextForComparison(fileCreate),
                StringComparison.Ordinal))
        {
            differences.Add("create_or_alter_keyword");
        }

        return differences.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string BuildModuleFileComparisonSummary(
        FileInfo file,
        ModuleFileDiff diff,
        ModuleChangedLineSummary changedLineSummary,
        bool exactMatch,
        bool normalizedMatch,
        bool bodyMatch,
        bool semanticMatch,
        string differenceKind,
        ModuleBodyDifference? firstBodyDifference)
    {
        var truncatedText = diff.Truncated ? "truncated" : "not truncated";
        var firstBodyText = firstBodyDifference is null
            ? "firstBodyDifference=none"
            : $"firstBodyDifference=body:{firstBodyDifference.BodyLine},db:{FormatNullableInt(firstBodyDifference.DatabaseLine)},file:{FormatNullableInt(firstBodyDifference.FileLine)}";
        return $"{differenceKind}; selected {file.Name}; exactMatch={FormatBool(exactMatch)}; normalizedMatch={FormatBool(normalizedMatch)}; bodyMatch={FormatBool(bodyMatch)}; semanticMatch={FormatBool(semanticMatch)}; hunks=total:{diff.TotalHunkCount},returned:{diff.ReturnedHunkCount},omitted:{diff.OmittedHunkCount}; changedLines=db:{changedLineSummary.Database},file:{changedLineSummary.File}; returnedDiffLines={changedLineSummary.Returned}; {firstBodyText}; {truncatedText}";
    }

    private static string FormatBool(bool value)
    {
        return value ? "true" : "false";
    }

    private static string FormatNullableInt(int? value)
    {
        return value?.ToString(CultureInfo.InvariantCulture) ?? "none";
    }
}
