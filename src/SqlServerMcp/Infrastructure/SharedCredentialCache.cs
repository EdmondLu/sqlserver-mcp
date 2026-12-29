using System.Collections.Concurrent;

namespace SqlServerMcp.Infrastructure;

internal sealed class SharedCredentialCache(IWindowsCredentialReader source) : IWindowsCredentialReader
{
    private readonly ConcurrentDictionary<string, Lazy<WindowsCredential>> _credentials = new(StringComparer.OrdinalIgnoreCase);
    private int _reads;
    internal int ReadCount => Volatile.Read(ref _reads);
    internal int Count => _credentials.Count;
    public void Invalidate(string id) => _credentials.TryRemove(id, out _);
    public void Clear() => _credentials.Clear();

    public WindowsCredential ReadGenericCredential(string target)
    {
        var entry = _credentials.GetOrAdd(target, key => new(() =>
        {
            var value = source.ReadGenericCredential(key);
            Interlocked.Increment(ref _reads);
            return value;
        }));
        try { return entry.Value; }
        catch
        {
            _credentials.TryRemove(new KeyValuePair<string, Lazy<WindowsCredential>>(target, entry));
            throw;
        }
    }
}
