using System.Text;
using SqlServerMcp.Core.Reports;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Extensions.FastReport;

internal sealed class ReportService(int maxLobMb, int maxResultMb)
{
    public object InspectReportPayload(
        string reportStringBase64,
        string? targetElementName,
        string? targetAttributeName,
        string? targetAttributeValue)
    {
        var inspection = ReportPayloadCodec.Inspect(
            reportStringBase64,
            maxLobMb,
            targetElementName,
            targetAttributeName,
            targetAttributeValue);
        return new
        {
            inspection,
            safeForBytePreservingStorage = inspection.ValidationPassed,
            fastReportRenderingValidated = false,
            summary = inspection.ValidationPassed
                ? "Base64/GZip/UTF-8/XML validation passed without reserializing the report bytes."
                : "Container and XML validation passed, but the optional target-node uniqueness assertion failed."
        };
    }

    public object CompareReportPayloads(
        string originalReportStringBase64,
        string candidateReportStringBase64,
        string? targetElementName,
        string? targetAttributeName,
        string? targetAttributeValue,
        string? originalFragmentBase64,
        string? replacementFragmentBase64)
    {
        var original = ReportPayloadCodec.Inspect(
            originalReportStringBase64,
            maxLobMb,
            targetElementName,
            targetAttributeName,
            targetAttributeValue);
        var candidate = ReportPayloadCodec.Inspect(
            candidateReportStringBase64,
            maxLobMb,
            targetElementName,
            targetAttributeName,
            targetAttributeValue);
        var comparison = ReportPayloadCodec.Compare(original, candidate);
        if ((originalFragmentBase64 is null) != (replacementFragmentBase64 is null))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Both originalFragmentBase64 and replacementFragmentBase64 are required for exact replacement proof.");
        }

        var exactReplacementProof = originalFragmentBase64 is null
            ? null
            : ReportPayloadCodec.ProveExactReplacement(
                original,
                candidate,
                originalFragmentBase64,
                replacementFragmentBase64!);
        return new
        {
            original,
            candidate,
            comparison,
            exactReplacementProof,
            safeForGuardedPatch = ReportPayloadCodec.IsSafeForGuardedPatch(
                candidate,
                comparison,
                exactReplacementProof),
            fastReportRenderingValidated = false,
            summary = comparison.DecompressedExactMatch
                ? "Decompressed report bytes are identical."
                : exactReplacementProof?.Proved == true && comparison.ByteLevelInvariantsPreserved
                    ? "Candidate is exactly one audited byte-fragment replacement and all required invariants are preserved."
                    : exactReplacementProof is null
                        ? "General comparison completed; exact fragment inputs are required before safeForGuardedPatch can be true."
                    : "Report bytes differ and at least one byte-level or structural invariant changed."
        };
    }

    public object GenerateGuardedReportPatch(
        string schema,
        string table,
        string keyColumn,
        string keyValue,
        string keySqlType,
        string reportColumn,
        string reportColumnSqlType,
        string originalReportStringBase64,
        string candidateReportStringBase64,
        string originalFragmentBase64,
        string replacementFragmentBase64,
        string? targetElementName,
        string? targetAttributeName,
        string? targetAttributeValue)
    {
        var original = ReportPayloadCodec.Inspect(
            originalReportStringBase64,
            maxLobMb,
            targetElementName,
            targetAttributeName,
            targetAttributeValue);
        var candidate = ReportPayloadCodec.Inspect(
            candidateReportStringBase64,
            maxLobMb,
            targetElementName,
            targetAttributeName,
            targetAttributeValue);
        var comparison = ReportPayloadCodec.Compare(original, candidate);
        var exactReplacementProof = ReportPayloadCodec.ProveExactReplacement(
            original,
            candidate,
            originalFragmentBase64,
            replacementFragmentBase64);
        var patch = GuardedReportPatchGenerator.Generate(
            schema,
            table,
            keyColumn,
            keyValue,
            keySqlType,
            reportColumn,
            reportColumnSqlType,
            originalReportStringBase64,
            candidateReportStringBase64,
            original,
            candidate,
            comparison,
            exactReplacementProof);
        var patchLengthBytes = Encoding.UTF8.GetByteCount(patch.Script);
        var maxResultBytes = maxResultMb * 1024L * 1024L;
        if (patchLengthBytes > maxResultBytes)
        {
            throw new SqlMcpException(
                ErrorCodes.ResultTooLarge,
                "Generated report patch exceeded the configured response limit.",
                $"patchLengthBytes={patchLengthBytes}; maxResultMb={maxResultMb}",
                "Review whether embedding both full values is appropriate, then raise limits.maxResultMb deliberately or use a smaller approved payload.");
        }

        return new
        {
            patch,
            patchLengthBytes,
            original,
            candidate,
            comparison,
            exactReplacementProof,
            toolExecutedDatabaseWrite = false,
            defaultExecutionMode = "read_only_preflight",
            fastReportRenderingValidated = false,
            summary = "Generated an auditable patch with exact byte-replacement proof. @Apply=0 performs read-only preflight and exits before locks or UPDATE; the MCP tool executed no database command."
        };
    }
}
