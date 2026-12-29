using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Configuration;

public sealed class LimitOptions
{
    public int DefaultLimit { get; set; } = 50;

    public int MaxRows { get; set; } = 500;

    public int MaxResultMb { get; set; } = 5;

    public int MaxTextLength { get; set; } = 1000;

    public int MaxLobMb { get; set; } = 50;

    public int MaxLobChunkSize { get; set; } = 262_144;

    public int LockTimeoutMs { get; set; } = 5000;

    private int? _commandTimeoutSeconds;

    // Respect a tighter cap when the default is omitted. Explicit conflicts
    // remain visible to V4Config.Validate in either JSON property order.
    public int CommandTimeoutSeconds
    {
        get => _commandTimeoutSeconds ?? Math.Min(60, MaxCommandTimeoutSeconds);
        set => _commandTimeoutSeconds = value;
    }

    public int MaxCommandTimeoutSeconds { get; set; } = 300;

    public int ConnectTimeoutSeconds { get; set; } = 10;

    public void Normalize()
    {
        DefaultLimit = Math.Clamp(DefaultLimit, 1, 500);
        MaxRows = Math.Clamp(MaxRows, 1, 5000);
        MaxResultMb = Math.Clamp(MaxResultMb, 1, 100);
        MaxTextLength = Math.Clamp(MaxTextLength, 100, 100_000);
        MaxLobMb = Math.Clamp(MaxLobMb, 1, 512);
        MaxLobChunkSize = Math.Clamp(MaxLobChunkSize, 1024, 1_048_576);
        LockTimeoutMs = Math.Clamp(LockTimeoutMs, 1, 60_000);
        CommandTimeoutSeconds = Math.Clamp(CommandTimeoutSeconds, 1, 300);
        MaxCommandTimeoutSeconds = Math.Clamp(MaxCommandTimeoutSeconds, CommandTimeoutSeconds, 300);
        ConnectTimeoutSeconds = Math.Clamp(ConnectTimeoutSeconds, 1, 60);
    }
}

public sealed class LoggingOptions
{
    public bool LogSql { get; set; }

    public int MaxFileSizeMb { get; set; } = 10;

    public int MaxRetainedFiles { get; set; } = 7;

    public void Normalize()
    {
        MaxFileSizeMb = Math.Clamp(MaxFileSizeMb, 1, 100);
        MaxRetainedFiles = Math.Clamp(MaxRetainedFiles, 1, 100);
    }
}

public sealed class ConnectionOptions
{
    public bool Encrypt { get; set; } = true;

    public bool TrustServerCertificate { get; set; }

    public string ApplicationIntent { get; set; } = "ReadOnly";
}

public sealed class ResponseOptions
{
    public const string ContentJson = "content_json";
    public const string StructuredOnly = "structured_only";
    public const string Dual = "dual";

    public string Format { get; set; } = ContentJson;

    public void Normalize()
    {
        Format = NormalizeFormat(Format);
    }

    internal static string NormalizeFormat(string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return ContentJson;
        }

        return format.Trim().ToLowerInvariant() switch
        {
            ContentJson => ContentJson,
            StructuredOnly => StructuredOnly,
            Dual => Dual,
            _ => throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                $"Unsupported response.format '{format}'.",
                $"Allowed values: {ContentJson}, {StructuredOnly}, {Dual}.")
        };
    }
}
