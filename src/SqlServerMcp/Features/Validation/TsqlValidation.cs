using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Features.Validation;

internal static class TsqlValidation
{
    internal static Dictionary<string, object?> FinalizeTsqlValidationResult(
        Dictionary<string, object?> result,
        string? detailLevel)
    {
        var normalizedDetailLevel = NormalizeValidationDetailLevel(detailLevel);
        var projected = new Dictionary<string, object?>(result, StringComparer.OrdinalIgnoreCase)
        {
            ["detailLevel"] = normalizedDetailLevel,
            ["detailsIncluded"] = normalizedDetailLevel == "full"
        };
        if (normalizedDetailLevel == "full")
        {
            return projected;
        }

        projected.Remove("references");
        projected.Remove("tempTables");
        projected.Remove("externalTempTables");
        projected.Remove("tableVariables");
        if (projected.TryGetValue("target", out var targetValue)
            && targetValue is Dictionary<string, object?> target)
        {
            var targetSummary = new Dictionary<string, object?>(target, StringComparer.OrdinalIgnoreCase);
            targetSummary.Remove("parameters");
            projected["target"] = targetSummary;
        }

        return projected;
    }

    internal static string NormalizeValidationDetailLevel(string? detailLevel)
    {
        var normalized = string.IsNullOrWhiteSpace(detailLevel)
            ? "summary"
            : detailLevel.Trim().ToLowerInvariant();
        if (normalized == "detailed") return "full";
        if (normalized is not ("summary" or "full"))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Invalid validation detailLevel.",
                detailLevel,
                "Use detailLevel 'summary' or 'full'.");
        }

        return normalized;
    }

    internal static async Task<TsqlReferenceValidation> ValidateTsqlReferencesAsync(
        SqlMetadataService source,
        TsqlScriptAnalysis analysis,
        List<TsqlValidationDiagnostic> diagnostics,
        IReadOnlySet<string>? plannedModules,
        CancellationToken cancellationToken)
    {
        var localReferences = analysis.ObjectReferences
            .Where(reference => !reference.Name.StartsWith('#'))
            .Where(reference => !reference.Name.Equals("inserted", StringComparison.OrdinalIgnoreCase))
            .Where(reference => !reference.Name.Equals("deleted", StringComparison.OrdinalIgnoreCase))
            .Where(reference => !analysis.CteNames.Contains(reference.Name, StringComparer.OrdinalIgnoreCase))
            .Where(reference => !analysis.Modules.Any(module =>
                reference.Schema.Equals(module.Target.Schema, StringComparison.OrdinalIgnoreCase)
                && reference.Name.Equals(module.Target.Name, StringComparison.OrdinalIgnoreCase)))
            .Where(reference => string.IsNullOrWhiteSpace(reference.Server))
            .Where(reference => string.IsNullOrWhiteSpace(reference.Database)
                                || reference.Database.Equals(source.ComparisonDatabase, StringComparison.OrdinalIgnoreCase))
            .GroupBy(reference => new { reference.Schema, reference.Name })
            .Select(group => group.First())
            .Take(500)
            .ToArray();
        var externalReferences = analysis.ObjectReferences
            .Where(reference => !string.IsNullOrWhiteSpace(reference.Server)
                                || (!string.IsNullOrWhiteSpace(reference.Database)
                                    && !reference.Database.Equals(source.ComparisonDatabase, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        foreach (var reference in externalReferences)
        {
            diagnostics.Add(new TsqlValidationDiagnostic(
                "external_reference_unverified",
                "warning",
                $"External reference '{BuildObjectDisplayName(reference)}' was not resolved against the target database.",
                reference.Line,
                reference.Column,
                BuildObjectDisplayName(reference),
                "Validate the referenced database or server separately."));
        }

        var objectRows = await source.LoadValidationObjectsAsync(localReferences, cancellationToken);
        var objectLookup = objectRows
            .GroupBy(row => SqlMetadataService.BuildTargetKey(row.Schema, row.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var objectResults = new List<TsqlObjectValidation>();
        foreach (var reference in localReferences)
        {
            var key = SqlMetadataService.BuildTargetKey(reference.Schema, reference.Name);
            if (!objectLookup.TryGetValue(key, out var found))
            {
                if (plannedModules?.Contains(key) == true)
                {
                    objectResults.Add(new TsqlObjectValidation(
                        reference.Schema,
                        reference.Name,
                        reference.Kind,
                        "local_deployment_set",
                        "module",
                        []));
                    continue;
                }

                diagnostics.Add(new TsqlValidationDiagnostic(
                    "unresolved_object",
                    "error",
                    $"Referenced object '{reference.Schema}.{reference.Name}' was not found.",
                    reference.Line,
                    reference.Column,
                    $"{reference.Schema}.{reference.Name}",
                    "Use find_objects with resolve to find the intended object."));
                objectResults.Add(new TsqlObjectValidation(
                    reference.Schema,
                    reference.Name,
                    reference.Kind,
                    "unresolved",
                    null,
                    []));
                continue;
            }

            objectResults.Add(new TsqlObjectValidation(
                found.Schema,
                found.Name,
                reference.Kind,
                "resolved",
                ObjectTypeMapper.ToPublicType(found.Type),
                found.Columns.OrderBy(column => column, StringComparer.OrdinalIgnoreCase).ToArray()));
        }

        objectResults.AddRange(externalReferences.Select(reference => new TsqlObjectValidation(
            reference.Schema,
            reference.Name,
            reference.Kind,
            "external_unverified",
            null,
            [])));
        objectResults.AddRange(analysis.ExternalTempTables.Select(reference => new TsqlObjectValidation(
            string.Empty,
            reference.Name,
            "temporary_table",
            "external_temp_table_contract",
            "temporary_table_contract",
            [])));

        foreach (var column in analysis.ColumnReferences.Where(reference => reference.Identifiers.Length >= 2))
        {
            if (column.Binding is not { Kind: "database_object", Schema: not null } binding)
            {
                continue;
            }

            var key = SqlMetadataService.BuildTargetKey(binding.Schema, binding.Name);
            if (!objectLookup.TryGetValue(key, out var found))
            {
                continue;
            }

            var columnName = column.Identifiers[^1];
            if (!found.Columns.Contains(columnName, StringComparer.OrdinalIgnoreCase))
            {
                diagnostics.Add(new TsqlValidationDiagnostic(
                    "unresolved_column",
                    "error",
                    $"Object '{found.Schema}.{found.Name}' has no column '{columnName}'.",
                    column.Line,
                    column.Column,
                    columnName,
                    $"Available columns: {string.Join(", ", found.Columns.OrderBy(value => value).Take(30))}"));
            }
        }

        var typeResults = await ValidateUserTypesAsync(source, analysis.UserTypes, diagnostics, cancellationToken);
        return new TsqlReferenceValidation(objectResults.ToArray(), typeResults);
    }

    private static async Task<TsqlTypeValidation[]> ValidateUserTypesAsync(
        SqlMetadataService source,
        IReadOnlyList<TsqlUserTypeReference> userTypes,
        List<TsqlValidationDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var uniqueTypes = userTypes
            .GroupBy(type => new { type.Schema, type.Name })
            .Select(group => group.First())
            .Take(200)
            .ToArray();
        if (uniqueTypes.Length == 0)
        {
            return [];
        }

        var lookup = await source.LoadValidationTypesAsync(uniqueTypes, cancellationToken);
        return uniqueTypes.Select(type =>
        {
            var exists = lookup.TryGetValue(SqlMetadataService.BuildTargetKey(type.Schema, type.Name), out var isTableType);
            if (!exists)
            {
                diagnostics.Add(new TsqlValidationDiagnostic(
                    "unresolved_type",
                    "error",
                    $"User-defined type '{type.Schema}.{type.Name}' was not found.",
                    type.Line,
                    type.Column,
                    $"{type.Schema}.{type.Name}",
                    "Create the type first or correct the parameter/column type."));
            }

            return new TsqlTypeValidation(
                type.Schema,
                type.Name,
                exists,
                exists ? isTableType : null);
        }).ToArray();
    }

    internal static void AddTargetParameterContractDiagnostics(
        IReadOnlyList<TsqlParameterDefinition> localParameters,
        IReadOnlyList<SqlMetadataService.ValidationParameter> targetParameters,
        List<TsqlValidationDiagnostic> diagnostics,
        TsqlModuleTarget? module)
    {
        var localLookup = localParameters
            .GroupBy(parameter => parameter.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var targetLookup = targetParameters
            .GroupBy(parameter => parameter.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var local in localLookup.Values)
        {
            if (!targetLookup.TryGetValue(local.Name, out var target))
            {
                diagnostics.Add(new TsqlValidationDiagnostic(
                    "type_warning",
                    "warning",
                    $"Parameter '{local.Name}' is new relative to the current target module.",
                    local.Line,
                    local.Column,
                    local.Name,
                    "Confirm callers will supply the new parameter or that it has a default."));
                continue;
            }

            if (!NormalizeTypeName(local.DataType).Equals(
                    NormalizeTypeName(target.DataType),
                    StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(new TsqlValidationDiagnostic(
                    "type_warning",
                    "warning",
                    $"Parameter '{local.Name}' changes type from '{target.DataType}' to '{local.DataType}'.",
                    local.Line,
                    local.Column,
                    local.Name,
                    "Review caller compatibility and implicit conversions."));
            }
        }

        foreach (var target in targetLookup.Values.Where(target => !localLookup.ContainsKey(target.Name)))
        {
            diagnostics.Add(new TsqlValidationDiagnostic(
                "type_warning",
                "warning",
                module is null
                    ? $"Target parameter '{target.Name}' is removed by the local script."
                    : $"Target parameter '{target.Name}' is removed by the local script for '{module.Schema}.{module.Name}'.",
                module?.Line,
                module?.Column,
                target.Name,
                "Review existing callers before deployment."));
        }
    }

    private static string NormalizeTypeName(string typeName)
    {
        return typeName.Replace("[", string.Empty, StringComparison.Ordinal)
            .Replace("]", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);
    }

    private static string BuildObjectDisplayName(TsqlObjectReference reference)
    {
        return string.Join(
            ".",
            new[] { reference.Server, reference.Database, reference.Schema, reference.Name }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    internal sealed record TsqlObjectValidation(
        string Schema,
        string Name,
        string Kind,
        string Status,
        string? Type,
        string[] Columns);

    internal sealed record TsqlTypeValidation(
        string Schema,
        string Name,
        bool Exists,
        bool? IsTableType);

    internal sealed record TsqlReferenceValidation(
        TsqlObjectValidation[] Objects,
        TsqlTypeValidation[] Types);
}
