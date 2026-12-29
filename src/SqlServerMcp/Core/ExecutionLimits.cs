using SqlServerMcp.Configuration;

namespace SqlServerMcp.Core;

internal interface IResponseContext
{
    string Format { get; }
    ExecutionLimits Limits { get; }
}

internal sealed record OfflineResponse(string Format, ExecutionLimits Limits) : IResponseContext
{
    internal static OfflineResponse Default { get; } = new(ResponseOptions.ContentJson, new(new LimitOptions()));
}

// Capture the validated values once, including a default timeout constrained by the user's cap.
internal sealed class ExecutionLimits(LimitOptions limits)
{
    public int DefaultLimit { get; } = limits.DefaultLimit;
    public int MaxRows { get; } = limits.MaxRows;
    public int MaxResultMb { get; } = limits.MaxResultMb;
    public int MaxTextLength { get; } = limits.MaxTextLength;
    public int MaxLobMb { get; } = limits.MaxLobMb;
    public int MaxLobChunkSize { get; } = limits.MaxLobChunkSize;
    public int LockTimeoutMs { get; } = limits.LockTimeoutMs;
    public int CommandTimeoutSeconds { get; } = limits.CommandTimeoutSeconds;
    public int MaxCommandTimeoutSeconds { get; } = limits.MaxCommandTimeoutSeconds;
    public int ConnectTimeoutSeconds { get; } = limits.ConnectTimeoutSeconds;

    public int ClampRows(int? requested) => requested is null or <= 0
        ? Math.Min(DefaultLimit, MaxRows)
        : Math.Clamp(requested.Value, 1, MaxRows);
}
