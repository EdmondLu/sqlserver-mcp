using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Features.Validation;

internal static class DeploymentAssessment
{
    internal static DeploymentReadiness EvaluateDeploymentReadiness(
        bool staticValidationPassed,
        string targetComparisonState)
    {
        var normalizedState = string.IsNullOrWhiteSpace(targetComparisonState)
            ? "inconclusive"
            : targetComparisonState.Trim().ToLowerInvariant();
        var targetCompared = normalizedState is "equivalent" or "definition_mismatch" or "target_missing";
        var targetDriftDetected = normalizedState == "definition_mismatch";
        var deploymentReady = staticValidationPassed
                              && normalizedState is "equivalent" or "target_missing";
        var reasonCodes = new List<string>();
        if (!staticValidationPassed)
        {
            reasonCodes.Add("STATIC_VALIDATION_FAILED");
        }

        switch (normalizedState)
        {
            case "definition_mismatch":
                reasonCodes.Add("TARGET_DRIFT_DETECTED");
                reasonCodes.Add("TARGET_LOGIC_MAY_BE_OVERWRITTEN");
                break;
            case "not_compared":
                reasonCodes.Add("TARGET_NOT_COMPARED");
                break;
            case "not_applicable":
                reasonCodes.Add("MODULE_TARGET_NOT_IDENTIFIED");
                break;
            case "inconclusive":
                reasonCodes.Add("TARGET_COMPARISON_INCONCLUSIVE");
                break;
        }

        return new DeploymentReadiness(
            normalizedState,
            targetCompared,
            targetDriftDetected,
            deploymentReady,
            deploymentReady ? "none" : targetDriftDetected ? "high" : "unknown",
            reasonCodes.ToArray());
    }

    internal static ReadyToDeployContract BuildReadyToDeployContract(
        bool staticValidationPassed,
        bool deploymentReady,
        bool preserveLegacyStaticSemantics)
    {
        return preserveLegacyStaticSemantics
            ? new ReadyToDeployContract(
                staticValidationPassed,
                "legacy_alias_of_staticValidationPassed",
                Deprecated: true)
            : new ReadyToDeployContract(
                deploymentReady,
                "conservative_alias_of_deploymentReady",
                Deprecated: false);
    }

    private static TargetComparisonFailure? ClassifyTargetComparisonFailure(SqlMcpException exception)
    {
        return exception.ErrorCode switch
        {
            ErrorCodes.ViewDefinitionPermissionRequired =>
                new TargetComparisonFailure(
                    exception.ErrorCode,
                    exception.Message,
                    exception.Detail,
                    exception.Hint ?? "Ask an authorized database administrator to review VIEW DEFINITION for the database user.",
                    "VIEW DEFINITION"),
            ErrorCodes.ModuleDefinitionNotAvailable =>
                new TargetComparisonFailure(
                    exception.ErrorCode,
                    exception.Message,
                    exception.Detail,
                    exception.Hint ?? "The module may be encrypted or otherwise unavailable. Compare it with controlled source control or the approved deployment artifact.",
                    null),
            ErrorCodes.SqlServerPermissionRequired =>
                new TargetComparisonFailure(
                    exception.ErrorCode,
                    exception.Message,
                    exception.Detail,
                    exception.Hint ?? "Ask an authorized administrator to review the SQL Server metadata permission reported by SQL Server.",
                    InferRequiredPermission(exception.Message)),
            _ => null
        };
    }

    internal static TargetComparisonFailure? ClassifyTargetComparisonFailure(Exception exception)
    {
        if (exception is SqlMcpException sql)
        {
            return ClassifyTargetComparisonFailure(sql);
        }

        if (!SqlQueryReader.IsMetadataPermissionError(exception))
        {
            return null;
        }

        return new TargetComparisonFailure(
            ErrorCodes.SqlServerPermissionRequired,
            "SQL Server denied read-only metadata access while comparing the target module.",
            exception.Message,
            "Ask an authorized administrator to review the reported metadata permission. The MCP does not execute GRANT statements.",
            InferRequiredPermission(exception.Message));
    }

    private static string? InferRequiredPermission(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        if (message.Contains("VIEW SERVER PERFORMANCE STATE", StringComparison.OrdinalIgnoreCase))
        {
            return "VIEW SERVER PERFORMANCE STATE";
        }

        if (message.Contains("VIEW SERVER STATE", StringComparison.OrdinalIgnoreCase))
        {
            return "VIEW SERVER STATE";
        }

        return message.Contains("VIEW DEFINITION", StringComparison.OrdinalIgnoreCase)
            ? "VIEW DEFINITION"
            : null;
    }

    internal static Dictionary<string, object?> BuildInconclusiveDeploymentResult(
        object validation,
        object module,
        bool staticValidationPassed,
        TargetComparisonFailure failure)
    {
        var deploymentAssessment = EvaluateDeploymentReadiness(staticValidationPassed, "inconclusive");
        var readyToDeployContract = BuildReadyToDeployContract(
            staticValidationPassed,
            deploymentAssessment.DeploymentReady,
            preserveLegacyStaticSemantics: false);
        return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["validation"] = validation,
            ["module"] = module,
            ["targetComparison"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["state"] = deploymentAssessment.TargetComparisonState,
                ["compared"] = false,
                ["matched"] = false,
                ["errorCode"] = failure.ErrorCode,
                ["message"] = failure.Message,
                ["detail"] = failure.Detail,
                ["hint"] = failure.Hint,
                ["requiredPermission"] = failure.RequiredPermission
            },
            ["staticValidationPassed"] = staticValidationPassed,
            ["targetDriftDetected"] = false,
            ["deploymentReady"] = deploymentAssessment.DeploymentReady,
            ["readyToDeploy"] = readyToDeployContract.ReadyToDeploy,
            ["readyToDeploySemantics"] = readyToDeployContract.Semantics,
            ["readyToDeployDeprecated"] = readyToDeployContract.Deprecated,
            ["deploymentAssessment"] = deploymentAssessment,
            ["deploymentRisk"] = null,
            ["nextActions"] = new[]
            {
                "Keep deployment blocked until the target definition can be compared.",
                failure.Hint
            }
        };
    }

    internal sealed record DeploymentReadiness(
        string TargetComparisonState,
        bool TargetCompared,
        bool TargetDriftDetected,
        bool DeploymentReady,
        string RiskLevel,
        string[] ReasonCodes);

    internal sealed record ReadyToDeployContract(
        bool ReadyToDeploy,
        string Semantics,
        bool Deprecated);

    internal sealed record TargetComparisonFailure(
        string ErrorCode,
        string Message,
        string? Detail,
        string Hint,
        string? RequiredPermission);
}
