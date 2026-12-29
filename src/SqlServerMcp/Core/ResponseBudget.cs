using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Core;

// The protocol adapter measures the serialized response, including its envelope.
// Callers that check before final formatting reserve space for the final timing fields.
internal readonly record struct ResponseBudget(int MaxResultMb)
{
    internal long MaxBytes => MaxResultMb * 1024L * 1024L;

    internal void EnsureFits(long measuredBytes, int reserveBytes = 0, string? hint = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(measuredBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(reserveBytes);
        if (measuredBytes > MaxBytes - reserveBytes)
            throw new SqlMcpException(ErrorCodes.ResultTooLarge, "Serialized query response exceeded maxResultMb.",
                hint: hint ?? "Reduce selected columns, shorten aliases, add filters, or lower maxRows; JSON structure and escaping count toward the limit.");
    }
}
