using SqlServerMcp.Core.Reports;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Extensions.FastReport;

internal static class ReportReplacementService
{
    internal static object Replace(
        int maxLobMb,
        int maxResultMb,
        Func<object, long> measure,
        string originalReportStringBase64,
        string originalFragmentBase64,
        string replacementFragmentBase64,
        string? targetElementName,
        string? targetAttributeName,
        string? targetAttributeValue,
        GuardedReportPatchTarget? patchTarget)
    {
        var build = ReportPayloadCodec.BuildReplacementCandidate(
            originalReportStringBase64,
            originalFragmentBase64,
            replacementFragmentBase64,
            maxLobMb,
            targetElementName,
            targetAttributeName,
            targetAttributeValue);
        var patchTargetComplete = patchTarget is not null
                                  && !string.IsNullOrWhiteSpace(patchTarget.Schema)
                                  && !string.IsNullOrWhiteSpace(patchTarget.Table)
                                  && !string.IsNullOrWhiteSpace(patchTarget.KeyColumn)
                                  && !string.IsNullOrWhiteSpace(patchTarget.KeyValue)
                                  && !string.IsNullOrWhiteSpace(patchTarget.KeySqlType)
                                  && !string.IsNullOrWhiteSpace(patchTarget.ReportColumn)
                                  && !string.IsNullOrWhiteSpace(patchTarget.ReportColumnSqlType);
        var response = new
        {
            build.CandidateReportStringBase64,
            original = build.Original,
            candidate = build.Candidate,
            comparison = build.Comparison,
            exactReplacementProof = build.ExactReplacementProof,
            build.SafeForGuardedPatch,
            outputPolicy = build.OutputPolicy,
            build.FastReportRenderingValidated,
            build.ValidationBoundary,
            nextRequest = new
            {
                toolName = "generate_guarded_report_patch",
                readyToCall = patchTargetComplete,
                requiredTargetArguments = patchTargetComplete
                    ? []
                    : new[]
                    {
                        "schema",
                        "table",
                        "keyColumn",
                        "keyValue",
                        "keySqlType",
                        "reportColumn",
                        "reportColumnSqlType"
                    },
                arguments = new
                {
                    schema = patchTarget?.Schema,
                    table = patchTarget?.Table,
                    keyColumn = patchTarget?.KeyColumn,
                    keyValue = patchTarget?.KeyValue,
                    keySqlType = patchTarget?.KeySqlType,
                    reportColumn = patchTarget?.ReportColumn,
                    reportColumnSqlType = patchTarget?.ReportColumnSqlType,
                    originalReportStringBase64,
                    candidateReportStringBase64 = build.CandidateReportStringBase64,
                    originalFragmentBase64,
                    replacementFragmentBase64,
                    targetElementName,
                    targetAttributeName,
                    targetAttributeValue
                }
            },
            toolConnectedToDatabase = false,
            summary = build.SafeForGuardedPatch
                ? patchTargetComplete
                    ? "Built a canonical Base64/GZip candidate by one exact decompressed-byte replacement without XML reserialization. nextRequest is ready for the offline generate_guarded_report_patch call."
                    : "Built a canonical Base64/GZip candidate by one exact decompressed-byte replacement without XML reserialization. Add the listed target arguments before calling generate_guarded_report_patch."
                : "Built an exact decompressed-byte replacement candidate, but one or more patch invariants are not preserved; review comparison and outputPolicy before proceeding."
        };
        var responseLengthBytes = measure(response);
        var maxResultBytes = maxResultMb * 1024L * 1024L;
        if (responseLengthBytes > maxResultBytes)
        {
            throw new SqlMcpException(
                ErrorCodes.ResultTooLarge,
                "Offline report replacement result exceeded the configured response limit.",
                $"responseLengthBytes={responseLengthBytes}; maxResultBytes={maxResultBytes}",
                "Use a smaller payload or raise limits.maxResultMb only after reviewing response-size impact.",
                errorDetails: new { responseLengthBytes, maxResultBytes, limitUnit = "bytes" });
        }

        return response;
    }
}

public sealed record GuardedReportPatchTarget(
    string Schema,
    string Table,
    string KeyColumn,
    string KeyValue,
    string KeySqlType,
    string ReportColumn,
    string ReportColumnSqlType);
