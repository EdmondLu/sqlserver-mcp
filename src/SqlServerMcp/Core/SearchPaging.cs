using System.Text;
using System.Text.Json;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Core;

internal readonly record struct SearchPaging(string CursorDatabase, JsonSerializerOptions JsonOptions)
{
    private sealed record PaginationCursor(int Offset, string Fingerprint);

    internal string EncodeCursor(int offset, string fingerprint)
    {
        var scopedFingerprint = $"{CursorDatabase}\n{fingerprint}";
        var json = JsonSerializer.Serialize(new PaginationCursor(offset, scopedFingerprint), JsonOptions);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    internal int DecodeCursor(string? cursor, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return 0;
        }

        var scopedFingerprint = $"{CursorDatabase}\n{fingerprint}";
        try
        {
            var base64 = cursor.Trim().Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + ((4 - base64.Length % 4) % 4), '=');
            var value = JsonSerializer.Deserialize<PaginationCursor>(
                Encoding.UTF8.GetString(Convert.FromBase64String(base64)),
                JsonOptions);
            if (value is null
                || value.Offset < 0
                || !string.Equals(value.Fingerprint, scopedFingerprint, StringComparison.Ordinal))
            {
                throw new FormatException();
            }

            return value.Offset;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Invalid or stale pagination cursor.",
                null,
                "Restart the request without cursor.");
        }
    }

    internal static object BuildResultInfo(
        int returned,
        int? limit,
        bool truncated,
        string? hint,
        string? reason = null,
        object? sections = null)
    {
        return new
        {
            returned,
            limit,
            truncated,
            reason,
            hint,
            sections
        };
    }

    internal static IReadOnlyList<string> SplitKeyword(string keyword)
    {
        return keyword
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(term => term.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToArray();
    }
}
