using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Core.Validation;
using SqlServerMcp.Features.LowCode;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using static SqlServerMcp.Features.Validation.DeploymentAssessment;
using static SqlServerMcp.Features.Validation.DeploymentSetOutput;
using static SqlServerMcp.Features.Validation.TsqlValidation;

namespace SqlServerMcp.Features.Validation;

internal static class ValidationExtensions
{
    // Reuse the request's bound metadata source without making Sql depend on Features.
    extension(SqlMetadataService source)
    {
        internal ValidationService Validation => new(source, source.LowCode, source.GetValidationTargetAsync, source.GetModuleDefinitionCoreAsync);
    }
}

internal sealed class ValidationService(
    SqlMetadataService source,
    IConfigPatchVerifier patches,
    Func<TsqlModuleTarget, CancellationToken, Task<SqlMetadataService.ValidationTarget>> loadTarget,
    Func<string, string, CancellationToken, Task<SqlMetadataService.ModuleDefinitionInfo>> readModule)
{
    internal async Task<object> ValidateTsqlFileAsync(
        string filePath,
        string? detailLevel,
        CancellationToken cancellationToken)
    {
        var decoded = await SqlFileTextDecoder.ReadSqlFileAsync(filePath, cancellationToken, SqlMetadataService.MaxCompareFileBytes);
        return await ValidateTsqlScriptAsync(decoded.Text, decoded.FullPath, detailLevel, cancellationToken);
    }

    internal async Task<object> ValidateTsqlScriptAsync(
        string script,
        string? sourceName,
        string? detailLevel,
        CancellationToken cancellationToken)
    {
        return await ValidateTsqlScriptCoreAsync(
            script,
            sourceName,
            plannedModules: null,
            detailLevel,
            cancellationToken);
    }

    internal async Task<object> ValidateDeploymentAsync(
        string filePath,
        string? detailLevel,
        string? diffMode,
        bool includeDiff,
        CancellationToken cancellationToken)
    {
        var file = SqlMetadataService.GetReadableCompareFile(filePath);
        var decoded = await SqlFileTextDecoder.ReadSqlFileAsync(file.FullName, cancellationToken, SqlMetadataService.MaxCompareFileBytes);
        var script = decoded.Text;
        var analysis = TsqlScriptAnalyzer.Analyze(script);
        if (analysis.Module is { } module)
            LocalCompareService.ValidateDeclaration(script, source.ComparisonDatabase, module.Schema, module.Name, "module");
        var validation = await ValidateTsqlScriptCoreAsync(
            script,
            file.FullName,
            plannedModules: null,
            detailLevel,
            cancellationToken);
        var validationElement = JsonSerializer.SerializeToElement(validation, JsonResponse.Options);
        var staticValidationPassed = validationElement.GetProperty("staticValidationPassed").GetBoolean();
        if (analysis.Module is null)
        {
            var notApplicable = EvaluateDeploymentReadiness(staticValidationPassed, "not_applicable");
            var readyToDeployContract = BuildReadyToDeployContract(
                staticValidationPassed,
                notApplicable.DeploymentReady,
                preserveLegacyStaticSemantics: false);
            return new
            {
                validation,
                module = (object?)null,
                targetComparison = new
                {
                    state = notApplicable.TargetComparisonState,
                    compared = notApplicable.TargetCompared
                },
                staticValidationPassed,
                targetDriftDetected = notApplicable.TargetDriftDetected,
                deploymentReady = notApplicable.DeploymentReady,
                readyToDeploy = readyToDeployContract.ReadyToDeploy,
                readyToDeploySemantics = readyToDeployContract.Semantics,
                readyToDeployDeprecated = readyToDeployContract.Deprecated,
                deploymentAssessment = notApplicable,
                nextActions = new[] { "Pass a CREATE OR ALTER procedure, function, view, or trigger file so a target module can be identified and compared." }
            };
        }

        var diffOptions = SqlMetadataService.BuildDiffOutputOptions(
            contextLines: 3,
            diffMode: string.IsNullOrWhiteSpace(diffMode) ? "summary" : diffMode,
            maxHunks: null,
            maxDiffLinesPerSide: null);
        try
        {
            var databaseModule = await readModule(
                analysis.Module.Schema,
                analysis.Module.Name,
                cancellationToken);
            var comparison = SqlMetadataService.BuildModuleFileComparison(databaseModule, file, script, diffOptions);
            var matched = comparison.DifferenceKind is "exact_match" or "wrapper_only" or "format_only" or "comment_only";
            var state = matched ? "equivalent" : "definition_mismatch";
            var deploymentAssessment = EvaluateDeploymentReadiness(staticValidationPassed, state);
            var readyToDeployContract = BuildReadyToDeployContract(
                staticValidationPassed,
                deploymentAssessment.DeploymentReady,
                preserveLegacyStaticSemantics: false);
            return new
            {
                validation,
                module = analysis.Module,
                targetComparison = new
                {
                    state,
                    compared = true,
                    matched,
                    comparison.DifferenceKind,
                    comparison.Summary,
                    comparison.ChangedLineSummary,
                    comparison.FirstBodyDifference,
                    comparison.DeploymentRisk,
                    diff = new
                    {
                        comparison.Diff.Mode,
                        comparison.Diff.Truncated,
                        comparison.Diff.TotalHunkCount,
                        comparison.Diff.ReturnedHunkCount,
                        comparison.Diff.OmittedHunkCount,
                        hunks = includeDiff ? comparison.Diff.Hunks : null
                    },
                    comparison = includeDiff ? comparison : null
                },
                staticValidationPassed,
                targetDriftDetected = deploymentAssessment.TargetDriftDetected,
                deploymentReady = deploymentAssessment.DeploymentReady,
                readyToDeploy = readyToDeployContract.ReadyToDeploy,
                readyToDeploySemantics = readyToDeployContract.Semantics,
                readyToDeployDeprecated = readyToDeployContract.Deprecated,
                deploymentAssessment,
                deploymentRisk = comparison.DeploymentRisk,
                nextActions = comparison.NextActions
            };
        }
        catch (SqlMcpException ex) when (ex.ErrorCode == ErrorCodes.ObjectNotFound)
        {
            var targetMissing = EvaluateDeploymentReadiness(staticValidationPassed, "target_missing");
            var readyToDeployContract = BuildReadyToDeployContract(
                staticValidationPassed,
                targetMissing.DeploymentReady,
                preserveLegacyStaticSemantics: false);
            return new
            {
                validation,
                module = analysis.Module,
                targetComparison = new
                {
                    state = targetMissing.TargetComparisonState,
                    compared = targetMissing.TargetCompared,
                    matched = false
                },
                staticValidationPassed,
                targetDriftDetected = false,
                deploymentReady = targetMissing.DeploymentReady,
                readyToDeploy = readyToDeployContract.ReadyToDeploy,
                readyToDeploySemantics = readyToDeployContract.Semantics,
                readyToDeployDeprecated = readyToDeployContract.Deprecated,
                deploymentAssessment = targetMissing,
                deploymentRisk = (object?)null,
                nextActions = targetMissing.DeploymentReady
                    ? new[] { "The target module is missing and the local file passed static validation; review and deploy it through your normal controlled deployment process." }
                    : new[] { "Fix static validation errors before deploying the missing target module." }
            };
        }
        catch (Exception ex) when (ClassifyTargetComparisonFailure(ex) is { } failure)
        {
            return BuildInconclusiveDeploymentResult(validation, analysis.Module, staticValidationPassed, failure);
        }
    }

    private async Task<object> ValidateTsqlScriptCoreAsync(
        string script,
        string? sourceName,
        IReadOnlySet<string>? plannedModules,
        string? detailLevel,
        CancellationToken cancellationToken)
    {
        var normalizedDetailLevel = NormalizeValidationDetailLevel(detailLevel);
        if (string.IsNullOrWhiteSpace(script))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "script is required.");
        }

        if (Encoding.UTF8.GetByteCount(script) > SqlMetadataService.MaxCompareFileBytes)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "T-SQL script is too large.",
                $"Maximum validation size is {SqlMetadataService.MaxCompareFileBytes} bytes.");
        }

        var stopwatch = Stopwatch.StartNew();
        var analysis = TsqlScriptAnalyzer.Analyze(script);
        var diagnostics = analysis.Diagnostics.ToList();
        var referenceValidation = await ValidateTsqlReferencesAsync(
            source,
            analysis,
            diagnostics,
            plannedModules,
            cancellationToken);
        var targets = new List<SqlMetadataService.ValidationTarget>(analysis.Modules.Length);
        foreach (var module in analysis.Modules)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var moduleTarget = await loadTarget(module.Target, cancellationToken);
            targets.Add(moduleTarget);
            if (moduleTarget.Exists)
            {
                AddTargetParameterContractDiagnostics(
                    module.Parameters,
                    moduleTarget.Parameters,
                    diagnostics,
                    analysis.Modules.Length > 1 ? module.Target : null);
            }
        }

        var target = targets.FirstOrDefault();
        var errorCount = diagnostics.Count(diagnostic => diagnostic.Severity == "error");
        var warningCount = diagnostics.Count(diagnostic => diagnostic.Severity == "warning");
        var warningCategories = diagnostics
            .Where(diagnostic => diagnostic.Severity == "warning")
            .Select(diagnostic => diagnostic.Category)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(category => category, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var referencedObjectsValid = referenceValidation.Objects.All(reference => reference.Status is "resolved" or "external_unverified" or "local_deployment_set" or "external_temp_table_contract");
        var referencedTypesValid = referenceValidation.Types.All(reference => reference.Exists);
        var staticValidationPassed = analysis.SyntaxValid
                                     && errorCount == 0
                                     && (analysis.Module is null || analysis.HasCreateOrAlter);
        var targetComparisonState = analysis.Module is null
            ? "not_applicable"
            : targets.Any(item => item.Exists) ? "not_compared" : "target_missing";
        var deploymentAssessment = EvaluateDeploymentReadiness(staticValidationPassed, targetComparisonState);
        var readyToDeployContract = BuildReadyToDeployContract(
            staticValidationPassed,
            deploymentAssessment.DeploymentReady,
            preserveLegacyStaticSemantics: true);
        stopwatch.Stop();

        var targetResult = target is null
            ? null
            : new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["schema"] = target.Schema,
                ["name"] = target.Name,
                ["type"] = target.Type,
                ["exists"] = target.Exists,
                ["status"] = target.Exists ? "target_exists" : "target_missing",
                ["parameterCount"] = target.Parameters.Length,
                ["parameters"] = target.Parameters
            };
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["ok"] = errorCount == 0,
            ["validationMode"] = "static_parse_and_metadata_no_execute",
            ["executed"] = false,
            ["databaseWritten"] = false,
            ["source"] = sourceName,
            ["scriptLength"] = script.Length,
            ["scriptSha256"] = SqlMetadataService.ComputeSha256Hex(script),
            ["syntaxValid"] = analysis.SyntaxValid,
            ["wrapper"] = new
            {
                hasCreateOrAlter = analysis.HasCreateOrAlter,
                module = analysis.Module
            },
            ["target"] = targetResult,
            ["localSyntaxValid"] = analysis.SyntaxValid,
            ["referencedObjectsValid"] = referencedObjectsValid,
            ["referencedTypesValid"] = referencedTypesValid,
            ["metadataValid"] = referencedObjectsValid && referencedTypesValid,
            ["staticValidationPassed"] = staticValidationPassed,
            ["legacyStaticReadyToDeploy"] = staticValidationPassed,
            ["deploymentReady"] = deploymentAssessment.DeploymentReady,
            ["readyToDeploy"] = readyToDeployContract.ReadyToDeploy,
            ["readyToDeploySemantics"] = readyToDeployContract.Semantics,
            ["readyToDeployDeprecated"] = readyToDeployContract.Deprecated,
            ["deploymentAssessment"] = deploymentAssessment,
            ["staticValidationState"] = errorCount > 0 ? "error" : warningCount > 0 ? "warning" : "valid",
            ["warnings"] = warningCategories,
            ["errorCount"] = errorCount,
            ["warningCount"] = warningCount,
            ["diagnosticCount"] = diagnostics.Count,
            ["diagnostics"] = diagnostics
                .OrderBy(diagnostic => diagnostic.Line ?? int.MaxValue)
                .ThenBy(diagnostic => diagnostic.Column ?? int.MaxValue)
                .ThenBy(diagnostic => diagnostic.Category, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            ["referenceSummary"] = new
            {
                objectCount = referenceValidation.Objects.Length,
                objectStatusCounts = referenceValidation.Objects
                    .GroupBy(reference => reference.Status, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase),
                typeCount = referenceValidation.Types.Length,
                missingTypeCount = referenceValidation.Types.Count(reference => !reference.Exists)
            },
            ["temporaryObjectSummary"] = new
            {
                tempTableCount = analysis.TempTables.Length,
                externalTempTableCount = analysis.ExternalTempTables.Length,
                tableVariableCount = analysis.TableVariables.Length
            },
            ["references"] = referenceValidation,
            ["tempTables"] = analysis.TempTables,
            ["externalTempTables"] = analysis.ExternalTempTables,
            ["tableVariables"] = analysis.TableVariables,
            ["elapsedMs"] = stopwatch.ElapsedMilliseconds
        };

        if (analysis.Modules.Length > 1)
        {
            result["modules"] = analysis.Modules.Select((module, index) => new
            {
                module.Target.Schema,
                module.Target.Name,
                module.Target.Type,
                module.Target.Line,
                module.Target.Column,
                targets[index].Exists,
                status = targets[index].Exists ? "target_exists" : "target_missing",
                parameterCount = targets[index].Parameters.Length,
                localParameterCount = module.Parameters.Length
            }).ToArray();
        }

        return FinalizeTsqlValidationResult(result, normalizedDetailLevel);
    }

    internal async Task<object> CompareModulesToFilesAsync(
        DeploymentModuleInput[] modules,
        string? diffMode,
        bool onlyMismatches,
        bool? includeDiff,
        int? maxTotalTokens,
        string[]? fields,
        CancellationToken cancellationToken)
    {
        if (modules is null || modules.Length == 0)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "modules is required.");
        }

        if (modules.Length > 100)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Deployment set is too large.",
                $"count={modules.Length}",
                "Pass at most 100 modules.");
        }

        var diffOptions = SqlMetadataService.BuildDiffOutputOptions(
            contextLines: 3,
            diffMode: string.IsNullOrWhiteSpace(diffMode) ? "summary" : diffMode,
            maxHunks: null,
            maxDiffLinesPerSide: null);
        var effectiveIncludeDiff = includeDiff ?? !diffOptions.Mode.Equals("summary", StringComparison.OrdinalIgnoreCase);
        var plannedModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in modules)
        {
            if (module is null || string.IsNullOrWhiteSpace(module.Name))
            {
                continue;
            }

            try
            {
                var (_, resolvedPlanSchema, resolvedPlanName) = source.ResolveComparisonTarget(
                    module.Schema,
                    module.Name);
                plannedModules.Add(SqlMetadataService.BuildTargetKey(resolvedPlanSchema, resolvedPlanName));
            }
            catch (SqlMcpException)
            {
                if (!string.IsNullOrWhiteSpace(module.Schema))
                {
                    plannedModules.Add(SqlMetadataService.BuildTargetKey(module.Schema, module.Name));
                }
            }
        }

        var items = new List<Dictionary<string, object?>>();
        for (var i = 0; i < modules.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var moduleInput = modules[i];
            if (moduleInput is null
                || string.IsNullOrWhiteSpace(moduleInput.Schema)
                || string.IsNullOrWhiteSpace(moduleInput.Name)
                || string.IsNullOrWhiteSpace(moduleInput.FilePath))
            {
                items.Add(new Dictionary<string, object?>
                {
                    ["deploymentOrder"] = i + 1,
                    ["schema"] = moduleInput?.Schema,
                    ["name"] = moduleInput?.Name,
                    ["filePath"] = moduleInput?.FilePath,
                    ["status"] = "local_invalid",
                    ["deploymentState"] = "inconclusive",
                    ["matched"] = false,
                    ["staticValidationState"] = "error",
                    ["warnings"] = Array.Empty<string>(),
                    ["errorCode"] = ErrorCodes.ConfigInvalid,
                    ["error"] = "schema, name, and filePath are required."
                });
                continue;
            }

            string moduleDatabase = source.ComparisonDatabase;
            string moduleSchema = moduleInput.Schema;
            string moduleName = moduleInput.Name;
            FileInfo file;
            string script;
            try
            {
                (moduleDatabase, moduleSchema, moduleName) = source.ResolveComparisonTarget(
                    moduleInput.Schema,
                    moduleInput.Name);
                (file, script) = await LocalCompareService.ReadCheckedFileAsync(
                    moduleDatabase, moduleSchema, moduleName, moduleInput.FilePath, "module", cancellationToken);
            }
            catch (SqlMcpException ex)
            {
                var localMissing = ex.ErrorCode == ErrorCodes.LocalMissing;
                items.Add(new Dictionary<string, object?>
                {
                    ["deploymentOrder"] = i + 1,
                    ["database"] = moduleDatabase,
                    ["schema"] = moduleSchema,
                    ["name"] = moduleName,
                    ["filePath"] = moduleInput.FilePath,
                    ["status"] = localMissing ? "local_missing" : "local_invalid",
                    ["deploymentState"] = "inconclusive",
                    ["matched"] = false,
                    ["staticValidationState"] = "error",
                    ["warnings"] = Array.Empty<string>(),
                    ["errorCode"] = ex.ErrorCode,
                    ["error"] = ex.Message
                });
                continue;
            }

            var validationObject = await ValidateTsqlScriptCoreAsync(
                script,
                file.FullName,
                plannedModules,
                detailLevel: "summary",
                cancellationToken);
            var validation = JsonSerializer.SerializeToElement(validationObject, JsonResponse.Options);
            var localSyntaxValid = validation.GetProperty("localSyntaxValid").GetBoolean();
            var referencedObjectsValid = validation.GetProperty("referencedObjectsValid").GetBoolean();
            var staticValidationPassed = validation.GetProperty("staticValidationPassed").GetBoolean();
            var staticValidationState = validation.GetProperty("staticValidationState").GetString() ?? "valid";
            var warnings = validation.GetProperty("warnings").EnumerateArray()
                .Select(value => value.GetString())
                .OfType<string>()
                .ToArray();
            try
            {
                var databaseModule = await readModule(
                    moduleSchema,
                    moduleName,
                    cancellationToken);
                var comparison = SqlMetadataService.BuildModuleFileComparison(databaseModule, file, script, diffOptions);
                var matched = comparison.DifferenceKind is "exact_match" or "wrapper_only" or "format_only" or "comment_only";
                var deploymentAssessment = EvaluateDeploymentReadiness(
                    staticValidationPassed,
                    matched ? "equivalent" : "definition_mismatch");
                var readyToDeployContract = BuildReadyToDeployContract(
                    staticValidationPassed,
                    deploymentAssessment.DeploymentReady,
                    preserveLegacyStaticSemantics: true);
                var item = new Dictionary<string, object?>
                {
                    ["deploymentOrder"] = i + 1,
                    ["database"] = moduleDatabase,
                    ["schema"] = databaseModule.Schema,
                    ["name"] = databaseModule.Name,
                    ["filePath"] = file.FullName,
                    ["status"] = comparison.DifferenceKind,
                    ["deploymentState"] = matched ? "equivalent" : "definition_mismatch",
                    ["matched"] = matched,
                    ["localSyntaxValid"] = localSyntaxValid,
                    ["referencedObjectsValid"] = referencedObjectsValid,
                    ["staticValidationPassed"] = staticValidationPassed,
                    ["deploymentReady"] = deploymentAssessment.DeploymentReady,
                    ["readyToDeploy"] = readyToDeployContract.ReadyToDeploy,
                    ["readyToDeploySemantics"] = readyToDeployContract.Semantics,
                    ["readyToDeployDeprecated"] = readyToDeployContract.Deprecated,
                    ["targetDriftDetected"] = deploymentAssessment.TargetDriftDetected,
                    ["deploymentRisk"] = comparison.DeploymentRisk,
                    ["staticValidationState"] = staticValidationState,
                    ["warnings"] = warnings,
                    ["summary"] = comparison.Summary
                };
                if (effectiveIncludeDiff)
                {
                    item["comparison"] = comparison;
                    item["diff"] = comparison.Diff;
                }

                items.Add(item);
            }
            catch (SqlMcpException ex) when (ex.ErrorCode == ErrorCodes.ObjectNotFound)
            {
                var deploymentAssessment = EvaluateDeploymentReadiness(staticValidationPassed, "target_missing");
                var readyToDeployContract = BuildReadyToDeployContract(
                    staticValidationPassed,
                    deploymentAssessment.DeploymentReady,
                    preserveLegacyStaticSemantics: true);
                var item = new Dictionary<string, object?>
                {
                    ["deploymentOrder"] = i + 1,
                    ["database"] = moduleDatabase,
                    ["schema"] = moduleSchema,
                    ["name"] = moduleName,
                    ["filePath"] = file.FullName,
                    ["status"] = "target_missing",
                    ["deploymentState"] = "not_deployed",
                    ["matched"] = false,
                    ["localSyntaxValid"] = localSyntaxValid,
                    ["referencedObjectsValid"] = referencedObjectsValid,
                    ["staticValidationPassed"] = staticValidationPassed,
                    ["deploymentReady"] = deploymentAssessment.DeploymentReady,
                    ["readyToDeploy"] = readyToDeployContract.ReadyToDeploy,
                    ["readyToDeploySemantics"] = readyToDeployContract.Semantics,
                    ["readyToDeployDeprecated"] = readyToDeployContract.Deprecated,
                    ["targetDriftDetected"] = false,
                    ["staticValidationState"] = staticValidationState,
                    ["warnings"] = warnings
                };
                if (effectiveIncludeDiff)
                {
                    item["validation"] = validationObject;
                }

                items.Add(item);
            }
            catch (SqlMcpException ex)
            {
                var readyToDeployContract = BuildReadyToDeployContract(
                    staticValidationPassed,
                    deploymentReady: false,
                    preserveLegacyStaticSemantics: true);
                var failedItem = new Dictionary<string, object?>
                {
                    ["deploymentOrder"] = i + 1,
                    ["schema"] = moduleInput.Schema,
                    ["name"] = moduleInput.Name,
                    ["filePath"] = file.FullName,
                    ["status"] = "error",
                    ["deploymentState"] = "inconclusive",
                    ["matched"] = false,
                    ["localSyntaxValid"] = localSyntaxValid,
                    ["referencedObjectsValid"] = referencedObjectsValid,
                    ["staticValidationPassed"] = staticValidationPassed,
                    ["deploymentReady"] = false,
                    ["readyToDeploy"] = readyToDeployContract.ReadyToDeploy,
                    ["readyToDeploySemantics"] = readyToDeployContract.Semantics,
                    ["readyToDeployDeprecated"] = readyToDeployContract.Deprecated,
                    ["targetDriftDetected"] = false,
                    ["staticValidationState"] = "error",
                    ["warnings"] = warnings,
                    ["errorCode"] = ex.ErrorCode,
                    ["error"] = ex.Message
                };
                AddConnectionDiagnostic(failedItem, ex);
                items.Add(failedItem);
            }
        }

        var statusCounts = items
            .Select(item => item["status"]?.ToString() ?? "unknown")
            .GroupBy(status => status, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var selectedItems = onlyMismatches
            ? items.Where(item => !string.Equals(item["deploymentState"]?.ToString(), "equivalent", StringComparison.OrdinalIgnoreCase)).ToList()
            : items;
        var projected = ProjectDeploymentItems(selectedItems, fields);
        var budgeted = ApplyDeploymentTokenBudget(projected, maxTotalTokens);
        return new
        {
            count = items.Count,
            returnedCount = budgeted.Items.Count,
            filteredCount = items.Count - selectedItems.Count,
            omittedCount = selectedItems.Count - budgeted.Items.Count,
            deploymentOrderPreserved = true,
            diffMode = diffOptions.Mode,
            onlyMismatches,
            includeDiff = effectiveIncludeDiff,
            maxTotalTokens = SqlMetadataService.NormalizeDeploymentTokenBudget(maxTotalTokens),
            statusCounts,
            deploymentState = SqlMetadataService.AggregateDeploymentState(items.Select(item => item["deploymentState"]?.ToString() ?? "inconclusive")),
            truncated = budgeted.Truncated,
            truncationReason = budgeted.Truncated ? "maxTotalTokens" : null,
            items = budgeted.Items
        };
    }

    internal async Task<object> VerifyDeploymentSetAsync(
        DeploymentTableInput[]? tables,
        DeploymentModuleInput[]? modules,
        DeploymentConfigPatchInput[]? configPatches,
        bool onlyMismatches,
        bool includeDiff,
        int? maxTotalTokens,
        string[]? fields,
        CancellationToken cancellationToken)
    {
        tables ??= [];
        modules ??= [];
        configPatches ??= [];
        var requestedCount = tables.Length + modules.Length + configPatches.Length;
        if (requestedCount == 0)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "At least one table, module, or config patch is required.");
        }

        if (requestedCount > 100)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Deployment set is too large.",
                $"count={requestedCount}",
                "Pass at most 100 combined deployment items.");
        }

        PreflightDeploymentTargets(tables, modules);
        var items = new List<Dictionary<string, object?>>();
        foreach (var table in tables)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (table is null)
            {
                items.Add(BuildDeploymentErrorItem(
                    "table",
                    "dbo",
                    string.Empty,
                    null,
                    new SqlMcpException(ErrorCodes.ConfigInvalid, "Table deployment item cannot be null.")));
                continue;
            }

            object result;
            string tableDatabase = source.ComparisonDatabase;
            string tableSchema = table.Schema;
            string tableName = table.Name;
            try
            {
                (tableDatabase, tableSchema, tableName) = source.ResolveComparisonTarget(
                    table.Schema,
                    table.Name);
                result = await LocalCompareService.CompareTableAsync(source.LocalComparison,
                    tableSchema,
                    tableName,
                    table.FilePath,
                    includeDetails: includeDiff,
                    includeDescriptions: table.IncludeDescriptions,
                    maxTotalTokens: 50_000,
                    fields: null,
                    cancellationToken);
            }
            catch (SqlMcpException ex)
            {
                items.Add(BuildDeploymentErrorItem("table", tableSchema, tableName, table.FilePath, ex));
                continue;
            }

            var element = JsonSerializer.SerializeToElement(result, JsonResponse.Options);
            var item = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["kind"] = "table",
                ["database"] = tableDatabase,
                ["schema"] = tableSchema,
                ["name"] = tableName,
                ["filePath"] = table.FilePath,
                ["status"] = GetJsonString(element, "status") ?? "inconclusive",
                ["deploymentState"] = GetJsonString(element, "deploymentState") ?? "inconclusive",
                ["staticValidationState"] = GetJsonString(element, "staticValidationState") ?? "valid",
                ["warnings"] = GetJsonProperty(element, "warnings"),
                ["summary"] = GetJsonString(element, "deploymentState") == "equivalent"
                    ? "Target table structure is equivalent to the deployment script."
                    : "Target table structure differs from the deployment script or could not be verified."
            };
            if (includeDiff)
            {
                item["details"] = element;
                item["diff"] = GetJsonProperty(element, "differences");
            }

            items.Add(item);
        }

        if (modules.Length > 0)
        {
            var moduleResult = await CompareModulesToFilesAsync(
                modules,
                includeDiff ? "compact" : "summary",
                onlyMismatches: false,
                includeDiff,
                maxTotalTokens: 50_000,
                fields: null,
                cancellationToken);
            var moduleElement = JsonSerializer.SerializeToElement(moduleResult, JsonResponse.Options);
            foreach (var moduleItem in moduleElement.GetProperty("items").EnumerateArray())
            {
                var item = moduleItem.EnumerateObject()
                    .ToDictionary(property => property.Name, property => (object?)property.Value.Clone(), StringComparer.OrdinalIgnoreCase);
                item["kind"] = "module";
                items.Add(item);
            }
        }

        foreach (var configPatch in configPatches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (configPatch is null)
            {
                items.Add(BuildDeploymentErrorItem(
                    "config_patch",
                    null,
                    string.Empty,
                    null,
                    new SqlMcpException(ErrorCodes.ConfigInvalid, "Configuration patch item cannot be null.")));
                continue;
            }

            object result;
            string patchDatabase = source.ComparisonDatabase;
            try
            {
                result = await patches.VerifyConfigPatchFileAsync(
                    configPatch.FilePath,
                    configPatch.Profile,
                    includeValues: includeDiff,
                    cancellationToken);
            }
            catch (SqlMcpException ex)
            {
                items.Add(BuildDeploymentErrorItem(
                    "config_patch",
                    null,
                    Path.GetFileName(configPatch.FilePath),
                    configPatch.FilePath,
                    ex));
                continue;
            }

            var element = JsonSerializer.SerializeToElement(result, JsonResponse.Options);
            var state = GetJsonString(element, "deploymentState") ?? "inconclusive";
            var item = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["kind"] = "config_patch",
                ["database"] = patchDatabase,
                ["schema"] = null,
                ["name"] = Path.GetFileName(configPatch.FilePath),
                ["filePath"] = configPatch.FilePath,
                ["profile"] = configPatch.Profile,
                ["status"] = state,
                ["deploymentState"] = state,
                ["staticValidationState"] = GetJsonProperty(element, "syntaxValid") is JsonElement syntax && syntax.ValueKind == JsonValueKind.True
                    ? "valid"
                    : "warning",
                ["warnings"] = GetJsonProperty(element, "diagnostics"),
                ["summary"] = $"Configuration patch state is {state}."
            };
            if (includeDiff)
            {
                item["details"] = element;
            }

            items.Add(item);
        }

        var stateCounts = items.Select(item => item.GetValueOrDefault("deploymentState")?.ToString() ?? "inconclusive")
            .GroupBy(state => state, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var deploymentState = SqlMetadataService.AggregateDeploymentState(items.Select(item => item.GetValueOrDefault("deploymentState")?.ToString() ?? "inconclusive"));
        var selected = onlyMismatches
            ? items.Where(item => item.GetValueOrDefault("deploymentState")?.ToString() is not ("deployed" or "equivalent")).ToList()
            : items;
        var projected = ProjectDeploymentItems(selected, fields);
        var budgeted = ApplyDeploymentTokenBudget(projected, maxTotalTokens);
        return new
        {
            deploymentState,
            count = items.Count,
            returnedCount = budgeted.Items.Count,
            filteredCount = items.Count - selected.Count,
            omittedCount = selected.Count - budgeted.Items.Count,
            onlyMismatches,
            includeDiff,
            maxTotalTokens = SqlMetadataService.NormalizeDeploymentTokenBudget(maxTotalTokens),
            stateCounts,
            truncated = budgeted.Truncated,
            truncationReason = budgeted.Truncated ? "maxTotalTokens" : null,
            items = budgeted.Items
        };
    }

    private void PreflightDeploymentTargets(DeploymentTableInput[] tables, DeploymentModuleInput[] modules)
    {
        for (var i = 0; i < tables.Length; i++)
            Check($"tables[{i}]", tables[i]?.Schema, tables[i]?.Name);
        for (var i = 0; i < modules.Length; i++)
            Check($"modules[{i}]", modules[i]?.Schema, modules[i]?.Name);

        void Check(string path, string? schema, string? name)
        {
            try
            {
                source.ResolveComparisonTarget(schema, name ?? "");
            }
            catch (SqlMcpException error)
            {
                throw V4Config.Invalid($"{path}: {error.Message}");
            }
        }
    }
}
