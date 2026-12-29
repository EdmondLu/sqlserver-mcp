using System.Collections.Concurrent;

namespace SqlServerMcp.Runtime;

internal interface IVersionedModule
{
    int ObjectId { get; }
    DateTime ModifyDate { get; }
}

// One instance per target. Legacy callers can still select a database within a service.
internal sealed class TargetMetadataCache<TModule, TEdge>(TimeProvider? clock = null)
    where TModule : IVersionedModule
{
    private static readonly TimeSpan Freshness = TimeSpan.FromSeconds(10);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, DatabaseState> _databases = new(StringComparer.OrdinalIgnoreCase);

    private sealed class DatabaseState
    {
        public readonly Slot<ModuleCatalog> Modules = new();
        public readonly Slot<TEdge[]> Dependencies = new();
    }

    private sealed record ModuleCatalog(TModule[] Modules, IReadOnlyDictionary<int, DateTime> Versions);

    // Detach both slots together. An in-flight refresh only publishes to its original
    // slot, so it cannot repopulate a cleared database or overwrite a newer result.
    public void Clear() => _databases.Clear();

    public void Clear(string database)
    {
        if (!string.IsNullOrWhiteSpace(database))
            _databases.TryRemove(database, out _);
    }

    private DatabaseState GetDatabase(string database) => _databases.GetOrAdd(database, static _ => new());

    public async Task<TModule[]> GetModulesAsync(string database,
        Func<CancellationToken, Task<TModule[]>> loadModules,
        Func<CancellationToken, Task<Dictionary<int, DateTime>>> loadVersions,
        CancellationToken cancellationToken)
    {
        var catalog = await GetDatabase(database).Modules.GetAsync(_clock, async (previous, token) =>
        {
            if (previous is not null)
            {
                var current = await loadVersions(token);
                if (previous.Versions.Count == current.Count &&
                    previous.Versions.All(pair => current.TryGetValue(pair.Key, out var date) && date == pair.Value))
                    return previous;
            }

            var modules = await loadModules(token);
            return new ModuleCatalog(modules, modules.ToDictionary(module => module.ObjectId, module => module.ModifyDate));
        }, cancellationToken);
        return catalog.Modules;
    }

    public Task<TEdge[]> GetDependenciesAsync(string database, Func<CancellationToken, Task<TEdge[]>> loadEdges,
        CancellationToken cancellationToken) =>
        GetDatabase(database).Dependencies.GetAsync(_clock, (_, token) => loadEdges(token), cancellationToken);

    // A single-object lookup can reuse a full snapshot, but should never trigger a full scan.
    public TEdge[]? GetFreshDependencies(string database) =>
        _databases.TryGetValue(database, out var state) ? state.Dependencies.Fresh(_clock.GetUtcNow()) : null;

    private sealed class Slot<T> where T : class
    {
        private sealed record Snapshot(DateTimeOffset ValidatedAt, T Value);
        private readonly SemaphoreSlim _gate = new(1, 1);
        private volatile Snapshot? _snapshot;

        public T? Fresh(DateTimeOffset now) =>
            _snapshot is { } cached && now - cached.ValidatedAt < Freshness ? cached.Value : null;

        public async Task<T> GetAsync(TimeProvider clock, Func<T?, CancellationToken, Task<T>> refresh,
            CancellationToken cancellationToken)
        {
            if (Fresh(clock.GetUtcNow()) is { } cached) return cached;

            await _gate.WaitAsync(cancellationToken);
            try
            {
                var now = clock.GetUtcNow();
                if (Fresh(now) is { } current) return current;

                var value = await refresh(_snapshot?.Value, cancellationToken);
                _snapshot = new Snapshot(now, value);
                return value;
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}
