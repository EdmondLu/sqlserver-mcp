using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace SqlServerMcp.Management;

internal sealed class LocalSession(TimeProvider clock)
{
    internal static readonly TimeSpan EntryLifetime = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(30);

    private readonly Lock _gate = new();
    private long _issued = clock.GetTimestamp();
    private string? _cookie;
    private string? _csrf;

    internal string? EntryToken { get; private set; } = NewSecret();

    internal bool TryExchange(string? token, out string cookie, out string csrf)
    {
        lock (_gate)
        {
            cookie = csrf = string.Empty;
            if (!Matches(EntryToken, token) || clock.GetElapsedTime(_issued) >= EntryLifetime)
            {
                return false;
            }

            // Consume and issue atomically, even for simultaneous requests.
            EntryToken = null;
            _issued = clock.GetTimestamp();
            cookie = _cookie = NewSecret();
            csrf = _csrf = NewSecret();
            return true;
        }
    }

    internal string? GetCsrf(string? cookie)
    {
        lock (_gate)
        {
            return Matches(_cookie, cookie) && clock.GetElapsedTime(_issued) < SessionLifetime
                ? _csrf : null;
        }
    }

    internal static bool Matches(string? expected, string? actual) =>
        expected is not null && actual is not null &&
        CryptographicOperations.FixedTimeEquals(
            MemoryMarshal.AsBytes(expected.AsSpan()), MemoryMarshal.AsBytes(actual.AsSpan()));

    private static string NewSecret() => RandomNumberGenerator.GetHexString(64);
}

// One listener, one local user. A global window avoids unbounded per-client
// buckets and cannot be bypassed with spoofed forwarding headers.
internal sealed class LocalRequestLimit(TimeProvider clock, int perMinute)
{
    private readonly Lock _gate = new();
    private long _start = clock.GetTimestamp();
    private int _count;

    internal bool TryAcquire()
    {
        lock (_gate)
        {
            if (clock.GetElapsedTime(_start) >= TimeSpan.FromMinutes(1))
            {
                _start = clock.GetTimestamp();
                _count = 0;
            }

            if (_count >= perMinute)
            {
                return false;
            }

            _count++;
            return true;
        }
    }
}
