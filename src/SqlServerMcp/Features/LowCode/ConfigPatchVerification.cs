using System.Data;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Sql;
using static SqlServerMcp.Core.SqlText;

namespace SqlServerMcp.Features.LowCode;

internal sealed partial class LowCodeService
{
    public async Task<object> VerifyConfigPatchFileAsync(
        string filePath,
        string? profile,
        bool includeValues,
        CancellationToken cancellationToken)
    {
        var (file, script) = await SqlFileTextDecoder.ReadCompareFileAsync(filePath, cancellationToken);
        return await VerifyConfigPatchAsync(file.FullName, script, profile, includeValues, cancellationToken);
    }

    internal async Task<object> VerifyConfigPatchAsync(
        string filePath,
        string script,
        string? profile,
        bool includeValues,
        CancellationToken cancellationToken)
    {
        var analysis = ConfigPatchAnalyzer.Analyze(script);
        var targets = _target.TextSearch.Targets
            .Where(target => target.Enabled)
            .Where(target => string.IsNullOrWhiteSpace(profile)
                             || target.Profile.Equals(profile, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var items = new List<object>();
        var verifiedTargets = new HashSet<TextSearchTargetOptions>();
        var metadataCandidates = new List<(int Index, ConfigPatchExpectation Patch, TextSearchTargetOptions[] Targets)>();
        foreach (var patch in analysis.Patches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tableTargets = targets.Where(target =>
                    target.Schema.Equals(patch.Schema, StringComparison.OrdinalIgnoreCase)
                    && target.Table.Equals(patch.Table, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var matchingTargets = tableTargets
                .Where(target => target.TextColumn.Equals(patch.Column, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (matchingTargets.Length != 1)
            {
                if (matchingTargets.Length == 0 && tableTargets.Any(target => IsMetadataColumn(target, patch.Column)))
                {
                    metadataCandidates.Add((items.Count, patch, tableTargets));
                }

                items.Add(new
                {
                    patch.Schema,
                    patch.Table,
                    patch.Column,
                    patch.Line,
                    patch.Operation,
                    deploymentState = "inconclusive",
                    status = matchingTargets.Length == 0 ? "target_not_allowlisted" : "target_ambiguous",
                    warning = "The patch target must match exactly one enabled textSearch target."
                });
                continue;
            }

            var target = matchingTargets[0];
            var allowedLocators = GetConfigPatchLocatorColumns(target);
            var locators = patch.Predicates
                .Where(predicate => allowedLocators.Contains(predicate.Column))
                .GroupBy(predicate => predicate.Column, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.Last())
                .ToArray();
            if (locators.Length == 0)
            {
                items.Add(new
                {
                    patch.Schema,
                    patch.Table,
                    patch.Column,
                    patch.Line,
                    patch.Operation,
                    deploymentState = "inconclusive",
                    status = "locator_missing",
                    warning = "No equality predicate on an allow-listed locator column was found."
                });
                continue;
            }

            var parameters = locators.Select((locator, index) => new LowCodeParameter(
                    $"@locator{index}", SqlDbType.NVarChar, (object?)locator.Value ?? DBNull.Value, 4000))
                .ToArray();
            var predicates = locators.Select((locator, index) => locator.Value is null
                    ? $"{QuoteIdentifier(locator.Column)} IS NULL"
                    : $"CONVERT(NVARCHAR(4000), {QuoteIdentifier(locator.Column)})=@locator{index}")
                .ToArray();
            var sql = $"""
                       SELECT TOP (2)
                           current_value=CONVERT(NVARCHAR(MAX), {QuoteIdentifier(target.TextColumn)})
                       FROM {QuoteIdentifier(target.Schema)}.{QuoteIdentifier(target.Table)}
                       WHERE {string.Join(" AND ", predicates)};
                       """;
            var currentRows = await _reader.ReadAsync(sql, parameters,
                reader => reader.GetNullableString("current_value"), cancellationToken);
            if (currentRows.Count != 1)
            {
                items.Add(new
                {
                    profile = target.Profile,
                    patch.Schema,
                    patch.Table,
                    patch.Column,
                    patch.Line,
                    patch.Operation,
                    locator = locators,
                    deploymentState = currentRows.Count == 0 ? "not_deployed" : "inconclusive",
                    status = currentRows.Count == 0 ? "target_row_missing" : "target_row_ambiguous",
                    rowCount = currentRows.Count
                });
                continue;
            }

            var currentValue = currentRows[0];
            verifiedTargets.Add(target);
            var state = ConfigPatchAnalyzer.EvaluateState(patch, currentValue);
            items.Add(new
            {
                profile = target.Profile,
                patch.Schema,
                patch.Table,
                patch.Column,
                patch.Line,
                patch.Operation,
                locator = locators,
                deploymentState = state,
                status = state,
                current = BuildConfigValueSummary(currentValue, includeValues),
                expected = patch.Operation == "set_literal"
                    ? BuildConfigValueSummary(patch.ExpectedValue, includeValues)
                    : null,
                replace = patch.Operation == "replace"
                    ? new
                    {
                        oldValueSha256 = patch.OldValue is null ? null : ComputeSha256Hex(patch.OldValue),
                        newValueSha256 = patch.NewValue is null ? null : ComputeSha256Hex(patch.NewValue),
                        oldValue = includeValues ? TruncateConfigValue(patch.OldValue) : null,
                        newValue = includeValues ? TruncateConfigValue(patch.NewValue) : null
                    }
                    : null
            });
        }

        // Metadata may precede the text assignment. Only skip it after a unique row was read on this table.
        foreach (var (index, patch, tableTargets) in metadataCandidates)
        {
            if (tableTargets.Any(verifiedTargets.Contains))
            {
                items[index] = new
                {
                    patch.Schema,
                    patch.Table,
                    patch.Column,
                    patch.Line,
                    patch.Operation,
                    deploymentState = "skipped",
                    status = "metadata_column_skipped"
                };
            }
        }

        var states = items.Select(item => JsonSerializer.SerializeToElement(item))
            .Select(item => item.GetProperty("deploymentState").GetString() ?? "inconclusive")
            .Where(state => state != "skipped")
            .ToArray();
        var deploymentState = DeploymentState.Aggregate(states);
        return new
        {
            filePath,
            profile,
            validationMode = "static_parse_and_allowlisted_readonly_lookup",
            executed = false,
            databaseWritten = false,
            syntaxValid = analysis.SyntaxValid,
            patchCount = analysis.Patches.Length,
            verifiedCount = states.Length,
            deploymentState,
            statusCounts = states.GroupBy(state => state, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase),
            diagnostics = analysis.Diagnostics,
            items
        };

        static bool IsMetadataColumn(TextSearchTargetOptions target, string column) =>
            column.Equals(target.UpdatedByColumn, StringComparison.OrdinalIgnoreCase)
            || column.Equals(target.CreatedByColumn, StringComparison.OrdinalIgnoreCase)
            || column.Equals(target.UpdatedAtColumn, StringComparison.OrdinalIgnoreCase)
            || column.Equals(target.CreatedAtColumn, StringComparison.OrdinalIgnoreCase)
            || target.LabelColumns.Contains(column, StringComparer.OrdinalIgnoreCase)
            || column.ToLowerInvariant() is "version_number" or "version_no" or "version"
                or "update_user" or "update_time" or "create_user" or "create_time"
                or "updated_by" or "updated_at" or "created_by" or "created_at";
    }

    private static HashSet<string> GetConfigPatchLocatorColumns(TextSearchTargetOptions target)
    {
        return new[]
            {
                target.KeyColumn,
                target.NameColumn,
                target.ContentKindColumn,
                target.CreatedAtColumn,
                target.UpdatedAtColumn,
                target.CreatedByColumn,
                target.UpdatedByColumn
            }
            .Concat(target.LabelColumns)
            .Where(column => !string.IsNullOrWhiteSpace(column))
            .Select(column => column!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private object BuildConfigValueSummary(string? value, bool includeValue)
    {
        return new
        {
            isNull = value is null,
            length = value?.Length,
            sha256 = value is null ? null : ComputeSha256Hex(value),
            value = includeValue ? TruncateConfigValue(value) : null
        };
    }

    private string? TruncateConfigValue(string? value)
    {
        if (value is null || value.Length <= _target.Limits.MaxTextLength)
        {
            return value;
        }

        return string.Concat(value.AsSpan(0, _target.Limits.MaxTextLength), "...<truncated>");
    }
}
