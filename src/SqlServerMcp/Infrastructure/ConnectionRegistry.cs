using System.Collections.Concurrent;
using System.Text.Json;
using Serilog;
using SqlServerMcp.Tools;
using ModelContextProtocol.Protocol;
using SqlServerMcp.Configuration;
using SqlServerMcp.Credentials;
using SqlServerMcp.Management;

namespace SqlServerMcp.Infrastructure;

// A snapshot never changes under an in-flight call. Pools are isolated by connection
// and each backend can resolve exactly one catalog, even for nested metadata calls.
internal sealed class ConnectionRegistry
{
    private sealed class SharedReader(IWindowsCredentialReader source) : IWindowsCredentialReader
    {
        private readonly ConcurrentDictionary<string, Lazy<WindowsCredential>> _credentials = new(StringComparer.OrdinalIgnoreCase);
        public void Invalidate(string id) => _credentials.TryRemove(id, out _);

        public WindowsCredential ReadGenericCredential(string target)
        {
            var entry = _credentials.GetOrAdd(target, key => new(() => source.ReadGenericCredential(key)));
            try { return entry.Value; }
            catch
            {
                _credentials.TryRemove(new KeyValuePair<string, Lazy<WindowsCredential>>(target, entry));
                throw;
            }
        }
    }

    private readonly SharedReader _sharedReader;
    private readonly Dictionary<(string Connection, string Database), SqlBackend> _targets = new();
    public V4Config Config { get; }
    public string Revision { get; init; } = "";
    public SqlBackend Offline { get; }
    public string[] Names => Config.Connections.Keys.Order(StringComparer.Ordinal).ToArray();
    public IEnumerable<SqlBackend> Backends => _targets.Values;

    public ConnectionRegistry(V4Config config, string path, IWindowsCredentialReader credentials)
    {
        Config = config;
        _sharedReader = new SharedReader(credentials);
        foreach (var options in config.Targets(path))
            _targets.Add((options.ConnectionName, options.Database), new SqlBackend(options, _sharedReader));
        Offline = new SqlBackend(new SqlServerMcpOptions
        {
            Database = "offline",
            Server = "offline",
            CredentialTarget = "",
            IsOffline = true,
            Limits = config.Limits,
            Response = config.Response
        }, new OfflineCredentials());
    }

    private sealed class OfflineCredentials : IWindowsCredentialReader
    {
        public WindowsCredential ReadGenericCredential(string target) =>
            throw new InvalidOperationException("Offline tools do not use credentials.");
    }

    public SqlBackend Lookup(string name, string database) =>
        _targets.TryGetValue((name, database), out var result)
            ? result : throw V4Config.Invalid("Unknown connection or database. Use list_connections for exact target names.");

    public CallToolResult OfflineResult(object result) =>
        JsonResponse.SuccessResult("catalog", result, Offline.Options, null, 0);

    internal SqlServerMcpOptions ResponseOptionsFor(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments != null && arguments.TryGetValue("connection", out var connection) &&
            arguments.TryGetValue("database", out var database) &&
            connection.ValueKind == JsonValueKind.String && database.ValueKind == JsonValueKind.String &&
            _targets.TryGetValue((connection.GetString()!, database.GetString()!), out var backend))
            return backend.Options;
        return Offline.Options;
    }

    public object Summary(string? savedRevision = null, string[]? restartReasons = null)
    {
        var restartRequired = restartReasons is { Length: > 0 };
        var targets = _targets.Values.Select(x => x.Options);
        return new
        {
            revision = Revision,
            effectiveRevision = Revision,
            savedRevision = savedRevision ?? Revision,
            restartRequired,
            restartReasons = restartReasons ?? [],
            limits = restartRequired ? null : new
            {
                Config.Limits.CommandTimeoutSeconds,
                Config.Limits.MaxCommandTimeoutSeconds,
                Config.Limits.ConnectTimeoutSeconds,
                Config.Limits.LockTimeoutMs
            },
            connections = (restartRequired ? Array.Empty<string>() : Names).Select(name => new
            {
                connection = name,
                Config.Connections[name].Description,
                Config.Connections[name].Tags,
                databases = targets.Where(x => x.ConnectionName == name).Select(x => new
                {
                    database = x.Database,
                    profile = x.Policy!.ProfileId,
                    x.Policy.ReadOnly,
                    permissions = DatabasePolicy.Names.Where(kv => x.Policy.Has(kv.Value)).Select(kv => kv.Key),
                    x.Policy.Extensions,
                    x.Security.AllowCrossDatabase,
                    x.Policy.AllowTempBatch,
                    x.Policy.IndirectWriteRisk
                })
            }),
            nonReadOnly = restartRequired ? [] : WritableTargets(),
            toolGroups = Config.ToolGroups
        };
    }

    public object[] WritableTargets() => Backends.Where(b => !b.Options.Policy!.ReadOnly)
        .Select(b => (object)new
        {
            connection = b.Options.ConnectionName,
            database = b.Options.Database,
            profile = b.Options.Policy!.ProfileId,
            b.Options.Policy.IndirectWriteRisk
        }).ToArray();

    public void InvalidateMetadata(SqlBackend changed)
    {
        foreach (var peer in Backends)
            if (peer.Options.Server.Equals(changed.Options.Server, StringComparison.OrdinalIgnoreCase)
                && peer.Options.Database.Equals(changed.Options.Database, StringComparison.OrdinalIgnoreCase))
                peer.Metadata.ClearMetadataCaches();
    }

    public string[] RefreshCredential(string connection)
    {
        if (!Config.Connections.TryGetValue(connection, out var definition))
            throw V4Config.Invalid("Unknown connection.");
        var id = definition.CredentialId;
        _sharedReader.Invalidate(id);
        var targets = Backends.Where(b => b.Options.CredentialTarget.Equals(id, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var backend in targets)
        {
            backend.Connections.Reload();
            backend.Metadata.ClearMetadataCaches();
        }
        return targets.Select(b => b.Options.ConnectionName).Distinct().Order(StringComparer.Ordinal).ToArray();
    }

    public void Retire()
    {
        foreach (var backend in Backends) backend.Connections.Reload();
    }

    public (SqlBackend Target, SqlBackend? Other) Authorize(string tool, IDictionary<string, JsonElement>? args)
    {
        string Required(string field) => args != null && args.TryGetValue(field, out var value) &&
            value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()! : throw V4Config.Invalid($"Explicit '{field}' is required.");
        if (tool == "list_connections") return (Offline, null);
        if (V4Tools.IsReport(tool))
        {
            if (!Config.ToolGroups.Contains("fastreport")) throw Denied("FastReport is disabled.");
            return (Offline, null);
        }
        var connection = Required("connection");
        if (!Config.Connections.ContainsKey(connection)) throw V4Config.Invalid("Unknown connection.");
        if (tool == "reload_connection") return (Offline, null);
        var selected = Lookup(connection, Required("database"));
        var policy = selected.Options.Policy!;
        var required = tool switch
        {
            "test_connection" or "health_check" => SqlPermission.None,
            "run_readonly_query" or "run_readonly_batch" or "read_lob" or "profile_column" or
                "describe_query_result" => SqlPermission.Select,
            "get_query_store_plan" or "get_query_store_summary" or "explain_query_plan" =>
                SqlPermission.Showplan | SqlPermission.Select,
            "inspect_lowcode_page" or "trace_lowcode_references" or "search_config_text" or
                "verify_config_patch_file" => SqlPermission.Select | SqlPermission.ViewDefinition,
            "deploy_tsql_script" when !policy.HasAnyDeployment => throw new SqlMcpException(
                ErrorCodes.DeploymentNotAllowed, "This database does not permit deployment or deployment previews."),
            "deploy_tsql_script" => SqlPermission.None, // each statement is checked by the deployment guard
            "execute_dml" when (policy.Permissions & (SqlPermission.Insert | SqlPermission.Update | SqlPermission.Delete)) == 0
                => throw Denied("This database does not permit data changes."),
            "execute_dml" => SqlPermission.None, // GuardedDataSql checks each statement
            "execute_procedure" => SqlPermission.Execute,
            "find_objects" or "describe_table" or "get_object_overview" or "search_sql_modules" or
                "get_module_definition" or "compare_modules" or "get_dependencies" or "find_usage" or
                "validate_tsql" or "compare_local_to_db" or "verify_deployment_set" or "batch_metadata"
                => SqlPermission.ViewDefinition,
            _ => throw Denied("Unregistered operation.")
        };
        if (!policy.Has(required)) throw Denied($"Tool '{tool}' requires {required}.");
        if (tool == "run_readonly_batch" && !policy.AllowTempBatch) throw Denied("Diagnostic batches are disabled.");
        if (V4Tools.IsLowCode(tool) ||
            (tool == "verify_deployment_set" && args!.TryGetValue("configPatches", out var patches)
                && (patches.ValueKind != JsonValueKind.Array || patches.GetArrayLength() != 0)))
            RequireLowCode(policy);
        if (tool == "compare_modules")
        {
            var other = Lookup(Required("otherConnection"), Required("otherDatabase"));
            if (!other.Options.Policy!.Has(SqlPermission.ViewDefinition))
                throw Denied("VIEW DEFINITION is required on both targets.");
            return (selected, other);
        }
        return (selected, null);
    }

    internal static void RequireLowCode(DatabasePolicy policy)
    {
        if (policy.Extensions.Length == 0 || !policy.Has(SqlPermission.Select | SqlPermission.ViewDefinition))
            throw Denied("Low-code access requires an enabled framework, SELECT and VIEW DEFINITION.");
    }

    private static SqlMcpException Denied(string reason) => new(ErrorCodes.SqlGuardRejected, reason);
}

/// <summary>Check the two exact files at the request boundary. No recursive working-directory watches.</summary>
internal sealed class RuntimeCatalog
{
    private readonly ConfigStore _store;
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

    public RuntimeCatalog(ConfigStore store, IWindowsCredentialReader? reader = null)
    {
        _store = store;
        _reader = reader ?? new CredentialVault(store.VaultPath);
        _vault = new VaultFile(store.VaultPath);
        _vaultRevision = _vault.Revision();
        var (config, revision) = store.Read();
        _active = NewGeneration(config, revision);
    }

    private Generation NewGeneration(V4Config config, string revision) =>
        new(new ConnectionRegistry(config, _store.FilePath, _reader) { Revision = revision });

    private static string[] RestartReasons(V4Config active, V4Config saved)
    {
        var changes = new List<string>();
        if (!active.Connections.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(saved.Connections.Keys))
            changes.Add("connections");
        if (!active.ToolGroups.ToHashSet(StringComparer.Ordinal).SetEquals(saved.ToolGroups))
            changes.Add("toolGroups");
        if (JsonSerializer.Serialize(active.Logging) != JsonSerializer.Serialize(saved.Logging))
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
