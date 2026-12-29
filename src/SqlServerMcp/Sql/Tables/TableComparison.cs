using System.Data;
using System.Text.Json;
using SqlServerMcp.Core;

namespace SqlServerMcp.Sql;

internal static class TableComparison
{
    internal static object BuildTableComparisonResult(
        string schema, string name, FileInfo file, TableScriptAnalysis analysis, TableSchemaModel? actual,
        bool includeDetails, bool includeDescriptions, int? maxTotalTokens, string[]? fields)
    {
        var staticValidationState = analysis.Diagnostics.Any(diagnostic => diagnostic.Severity == "error")
            ? "error"
            : analysis.Diagnostics.Any(diagnostic => diagnostic.Severity == "warning") ? "warning" : "valid";
        var warnings = analysis.Diagnostics
            .Where(diagnostic => diagnostic.Severity == "warning")
            .Select(diagnostic => diagnostic.Category)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(category => category, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (analysis.Table is null)
        {
            var invalid = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["schema"] = schema,
                ["name"] = name,
                ["filePath"] = file.FullName,
                ["status"] = "local_invalid",
                ["deploymentState"] = "inconclusive",
                ["equivalent"] = false,
                ["staticValidationState"] = staticValidationState,
                ["warnings"] = warnings,
                ["descriptionsCompared"] = includeDescriptions,
                ["differenceCount"] = 0,
                ["differenceSummary"] = new Dictionary<string, int>(),
                ["diagnosticCount"] = analysis.Diagnostics.Length
            };
            if (includeDetails)
            {
                invalid["analysis"] = analysis;
            }

            return FinalizeTableComparisonResult(invalid, includeDetails, fields, maxTotalTokens);
        }

        if (actual is not null)
        {
            var comparison = TableScriptAnalyzer.Compare(analysis.Table, actual, includeDescriptions);
            var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["schema"] = actual.Schema,
                ["name"] = actual.Name,
                ["filePath"] = file.FullName,
                ["status"] = comparison.Equivalent ? "equivalent" : "definition_mismatch",
                ["deploymentState"] = comparison.Equivalent ? "equivalent" : "definition_mismatch",
                ["equivalent"] = comparison.Equivalent,
                ["staticValidationState"] = staticValidationState,
                ["warnings"] = warnings,
                ["descriptionsCompared"] = includeDescriptions,
                ["differenceCount"] = comparison.Differences.Length,
                ["differenceSummary"] = comparison.Differences
                    .GroupBy(difference => difference.Section, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase),
                ["diagnosticCount"] = analysis.Diagnostics.Length
            };
            if (includeDetails)
            {
                result["local"] = analysis.Table;
                result["target"] = actual;
                result["differences"] = comparison.Differences;
                result["diagnostics"] = analysis.Diagnostics;
            }

            return FinalizeTableComparisonResult(result, includeDetails, fields, maxTotalTokens);
        }
        else
        {
            var missing = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["schema"] = schema,
                ["name"] = name,
                ["filePath"] = file.FullName,
                ["status"] = "target_missing",
                ["deploymentState"] = "not_deployed",
                ["equivalent"] = false,
                ["staticValidationState"] = staticValidationState,
                ["warnings"] = warnings,
                ["descriptionsCompared"] = includeDescriptions,
                ["differenceCount"] = 0,
                ["differenceSummary"] = new Dictionary<string, int>(),
                ["diagnosticCount"] = analysis.Diagnostics.Length
            };
            if (includeDetails)
            {
                missing["local"] = analysis.Table;
                missing["diagnostics"] = analysis.Diagnostics;
            }

            return FinalizeTableComparisonResult(missing, includeDetails, fields, maxTotalTokens);
        }
    }

    internal static string AggregateDeploymentState(IEnumerable<string> states) => Core.DeploymentState.Aggregate(states);

    internal static Dictionary<string, object?> FinalizeTableComparisonResult(
        Dictionary<string, object?> result,
        bool includeDetails,
        string[]? fields,
        int? maxTotalTokens)
    {
        var requestedFields = fields?
            .Where(field => !string.IsNullOrWhiteSpace(field))
            .Select(field => field.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] essentialFields =
        [
            "schema",
            "name",
            "filePath",
            "status",
            "deploymentState",
            "equivalent",
            "staticValidationState",
            "warnings",
            "descriptionsCompared",
            "differenceCount",
            "differenceSummary",
            "diagnosticCount"
        ];
        var projected = requestedFields is null || requestedFields.Count == 0
            ? new Dictionary<string, object?>(result, StringComparer.OrdinalIgnoreCase)
            : result
                .Where(pair => essentialFields.Contains(pair.Key, StringComparer.OrdinalIgnoreCase)
                               || requestedFields.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var normalizedBudget = NormalizeDeploymentTokenBudget(maxTotalTokens);
        projected["includeDetailsRequested"] = includeDetails;
        projected["detailsIncluded"] = includeDetails
                                       && projected.Keys.Any(key => key is "local" or "target" or "differences" or "diagnostics" or "analysis");
        projected["maxTotalTokens"] = normalizedBudget;
        projected["truncated"] = false;
        projected["truncationReason"] = null;
        projected["omittedDifferenceCount"] = 0;

        var maxCharacters = normalizedBudget * 4;
        if (JsonSerializer.Serialize(projected, JsonResponse.Options).Length <= maxCharacters)
        {
            return projected;
        }

        string[] detailFields = ["local", "target", "differences", "diagnostics", "analysis"];
        var availableDetails = detailFields
            .Where(projected.ContainsKey)
            .ToDictionary(field => field, field => projected[field], StringComparer.OrdinalIgnoreCase);
        foreach (var detailField in detailFields)
        {
            projected.Remove(detailField);
        }

        var differences = availableDetails.TryGetValue("differences", out var rawDifferences)
            ? EnumerateDetailItems(rawDifferences)
            : [];
        var returnedDifferences = new List<object?>();
        foreach (var difference in differences)
        {
            var candidateDifferences = returnedDifferences.Append(difference).ToArray();
            projected["differences"] = candidateDifferences;
            projected["omittedDifferenceCount"] = differences.Count - candidateDifferences.Length;
            projected["detailsIncluded"] = true;
            projected["truncated"] = projected["omittedDifferenceCount"] is > 0;
            projected["truncationReason"] = projected["truncated"] is true ? "maxTotalTokens" : null;
            if (JsonSerializer.Serialize(projected, JsonResponse.Options).Length > maxCharacters)
            {
                projected.Remove("differences");
                projected["detailsIncluded"] = returnedDifferences.Count > 0;
                break;
            }

            returnedDifferences.Add(difference);
        }

        if (returnedDifferences.Count > 0)
        {
            projected["differences"] = returnedDifferences.ToArray();
        }

        projected["omittedDifferenceCount"] = differences.Count - returnedDifferences.Count;
        if (returnedDifferences.Count == differences.Count)
        {
            foreach (var detailField in new[] { "diagnostics", "analysis", "local", "target" })
            {
                if (!availableDetails.TryGetValue(detailField, out var detail))
                {
                    continue;
                }

                projected[detailField] = detail;
                if (JsonSerializer.Serialize(projected, JsonResponse.Options).Length > maxCharacters)
                {
                    projected.Remove(detailField);
                }
            }
        }

        var includedDetails = detailFields.Any(projected.ContainsKey);
        var omittedDetails = availableDetails.Keys.Any(field => !projected.ContainsKey(field))
                             || returnedDifferences.Count < differences.Count;
        projected["detailsIncluded"] = includedDetails;
        projected["truncated"] = omittedDetails;
        projected["truncationReason"] = omittedDetails ? "maxTotalTokens" : null;
        return projected;
    }

    private static List<object?> EnumerateDetailItems(object? value)
    {
        if (value is null || value is string)
        {
            return [];
        }

        if (value is JsonElement { ValueKind: JsonValueKind.Array } json)
        {
            return json.EnumerateArray().Select(item => (object?)item.Clone()).ToList();
        }

        if (value is System.Collections.IEnumerable enumerable)
        {
            return enumerable.Cast<object?>().ToList();
        }

        return [];
    }

    internal static int NormalizeDeploymentTokenBudget(int? requested) => Math.Clamp(requested ?? 4000, 512, 50_000);
}
