using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Core;

internal static class MetadataIdentifier
{
    internal static void Validate(string value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Contains('\0'))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, $"{parameter} must be one non-empty SQL identifier of at most 128 characters; supply schema and name separately.");
        }
    }
}
