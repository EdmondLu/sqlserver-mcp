using System.Security.Cryptography;
using System.Text;

namespace SqlServerMcp.Core;

internal static class SqlText
{
    internal static bool IsSafeIdentifier(string value)
    {
        return value.Length is > 0 and <= 128
               && value.All(character => char.IsLetterOrDigit(character) || character == '_' || character == '#');
    }

    internal static string QuoteIdentifier(string identifier)
    {
        return $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";
    }

    internal static string BuildTargetKey(string schema, string table)
    {
        return $"{schema}.{table}";
    }

    internal static string ComputeSha256Hex(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
