using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Credentials;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Runtime;

/// <summary>Check the two exact files at the request boundary. No recursive working-directory watches.</summary>
internal sealed class RuntimeCatalog
{
    private readonly ConfigStore _store;
    private readonly MeasureResponse _measureResponse;
    private readonly IWindowsCredentialReader _reader;
    private readonly object _gate = new();
    private readonly VaultFile _vault;
    private Generation _active;
    private string? _vaultRevision;

    private sealed class Generation(ConnectionRegistry registry)
    {
        public ConnectionRegistry Registry { get; } = registry;
        public int Users;
    }

    // A request keeps its generation alive through its last SQL call. Only the
    // last release clears a retired pool, outside the catalog lock.
    internal sealed class RequestLease(ConnectionRegistry registry, string savedRevision, string[] restartReasons,
        Action release) : IDisposable
    {
        private Action? _release = release;
        public ConnectionRegistry Registry { get; } = registry;
        public object Summary() => Registry.Summary(savedRevision, restartReasons);
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    public RuntimeCatalog(ConfigStore store, MeasureResponse measureResponse, IWindowsCredentialReader? reader = null)
    {
        _store = store;
        _measureResponse = measureResponse ?? throw new ArgumentNullException(nameof(measureResponse));
        _reader = reader ?? new CredentialVault(store.VaultPath);
        _vault = new VaultFile(store.VaultPath);
        _vaultRevision = _vault.Revision();
        var (config, revision) = store.Read();
        _active = NewGeneration(config, revision);
    }

    private Generation NewGeneration(V4Config config, string revision) =>
        new(new ConnectionRegistry(config, _store.FilePath, _reader, _measureResponse) { Revision = revision });

    private static string[] RestartReasons(CompiledCatalog active, V4Config saved)
    {
        var changes = new List<string>();
        if (!active.Connections.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(saved.Connections.Keys))
            changes.Add("connections");
        if (!active.ToolGroups.ToHashSet(StringComparer.Ordinal).SetEquals(saved.ToolGroups))
            changes.Add("toolGroups");
        if (active.Logging.LogSql != saved.Logging.LogSql ||
            active.Logging.MaxFileSizeMb != saved.Logging.MaxFileSizeMb ||
            active.Logging.MaxRetainedFiles != saved.Logging.MaxRetainedFiles)
            changes.Add("logging");
        return changes.ToArray();
    }

    public ConnectionRegistry Current => Volatile.Read(ref _active).Registry;

    // Only used to construct the startup catalog and by tests. Tool invocation uses Acquire.
    public ConnectionRegistry Snapshot()
    {
        using var lease = Acquire();
        return lease.Registry;
    }

    public RequestLease Acquire(bool discovery = false)
    {
        ConnectionRegistry? retire = null;
        RequestLease lease;
        lock (_gate)
        {
            var bytes = _store.ReadBytes()!;
            var revision = ConfigStore.Revision(bytes);
            var vaultRevision = _vault.Revision();
            string[] reasons = [];
            if (revision != _active.Registry.Revision || vaultRevision is null || vaultRevision != _vaultRevision)
            {
                var config = V4Config.Parse(bytes);
                reasons = RestartReasons(_active.Registry.Config, config);
                if (reasons.Length > 0)
                {
                    if (!discovery)
                        throw V4Config.Invalid("Connection names, tools or logging changed. Restart MCP and refresh the tool catalog.");
                }
                else
                {
                    var prior = _active;
                    Volatile.Write(ref _active, NewGeneration(config, revision));
                    _vaultRevision = vaultRevision;
                    if (prior.Users == 0) retire = prior.Registry;
                    Log.Information("Applied configuration. Non-read-only targets: {@Targets}", _active.Registry.WritableTargets());
                }
            }

            var generation = _active;
            generation.Users++;
            lease = new RequestLease(generation.Registry, revision, reasons, () => Release(generation));
        }
        retire?.Retire();
        return lease;
    }

    private void Release(Generation generation)
    {
        lock (_gate)
        {
            if (--generation.Users != 0 || ReferenceEquals(_active, generation)) return;
        }
        generation.Registry.Retire();
    }
}
