using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Runtime;

// A snapshot never changes under an in-flight call. Pools are isolated by connection
// and each backend can resolve exactly one catalog, even for nested metadata calls.
internal sealed class ConnectionRegistry
{
    private readonly SharedCredentialCache _sharedReader;
    internal int CachedCredentialCount => _sharedReader.Count;
    private readonly Dictionary<TargetId, TargetRuntime> _targets = new();
    public CompiledCatalog Config { get; }
    public string Revision { get; init; } = "";
    public OfflineResponse Offline => Config.Offline;
    public string[] Names => Config.Connections.Keys.Order(StringComparer.Ordinal).ToArray();
    public IEnumerable<TargetRuntime> Backends => _targets.Values;

    public ConnectionRegistry(V4Config config, string path, IWindowsCredentialReader credentials, MeasureResponse measureResponse)
    {
        Config = ConfigCompiler.Compile(config, path);
        _sharedReader = new SharedCredentialCache(credentials);
        foreach (var target in Config.Targets)
            _targets.Add(target.Id, new TargetRuntime(target, _sharedReader, measureResponse));
    }

    public TargetRuntime Lookup(string name, string database) =>
        _targets.TryGetValue(new TargetId(name, database), out var result)
            ? result : throw V4Config.Invalid("Unknown connection or database. Use list_connections for exact target names.");

    internal IResponseContext ResponseOptionsFor(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments != null && arguments.TryGetValue("connection", out var connection) &&
            arguments.TryGetValue("database", out var database) &&
            connection.ValueKind == JsonValueKind.String && database.ValueKind == JsonValueKind.String &&
            _targets.TryGetValue(new TargetId(connection.GetString()!, database.GetString()!), out var backend))
            return backend.Options;
        return Offline;
    }

    public object Summary(string? savedRevision = null, string[]? restartReasons = null)
    {
        var restartRequired = restartReasons is { Length: > 0 };
        var targets = Config.Targets;
        return new
        {
            revision = Revision,
            effectiveRevision = Revision,
            savedRevision = savedRevision ?? Revision,
            restartRequired,
            restartReasons = restartReasons ?? [],
            limits = restartRequired ? null : new
            {
                Offline.Limits.CommandTimeoutSeconds,
                Offline.Limits.MaxCommandTimeoutSeconds,
                Offline.Limits.ConnectTimeoutSeconds,
                Offline.Limits.LockTimeoutMs
            },
            connections = (restartRequired ? Array.Empty<string>() : Names).Select(name => new
            {
                connection = name,
                Config.Connections[name].Description,
                Config.Connections[name].Tags,
                databases = targets.Where(x => x.ConnectionName == name).Select(x => new
                {
                    database = x.Database,
                    profile = x.Policy.ProfileId,
                    x.Policy.ReadOnly,
                    permissions = DatabasePolicy.Names.Where(kv => x.Policy.Has(kv.Value)).Select(kv => kv.Key),
                    x.Policy.Extensions,
                    x.Policy.AllowCrossDatabase,
                    x.Policy.AllowTempBatch,
                    x.Policy.IndirectWriteRisk
                })
            }),
            nonReadOnly = restartRequired ? [] : WritableTargets(),
            toolGroups = Config.ToolGroups
        };
    }

    public object[] WritableTargets() => Config.Targets.Where(t => !t.Policy.ReadOnly)
        .Select(t => (object)new
        {
            connection = t.ConnectionName,
            database = t.Database,
            profile = t.Policy.ProfileId,
            t.Policy.IndirectWriteRisk
        }).ToArray();

    public void InvalidateMetadata(TargetRuntime changed)
    {
        foreach (var peer in Backends)
            if (peer.Options.Server.Equals(changed.Options.Server, StringComparison.OrdinalIgnoreCase)
                && peer.Options.Database.Equals(changed.Options.Database, StringComparison.OrdinalIgnoreCase))
                peer.ClearMetadataCaches();
    }

    public string[] RefreshCredential(string connection)
    {
        if (!Config.Connections.TryGetValue(connection, out var definition))
            throw V4Config.Invalid("Unknown connection.");
        var id = definition.CredentialId;
        _sharedReader.Invalidate(id);
        var targets = Backends.Where(b => b.Options.Endpoint.CredentialId.Equals(id, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var backend in targets)
        {
            backend.Executor.Reload();
            backend.ClearMetadataCaches();
        }
        return targets.Select(b => b.Options.ConnectionName).Distinct().Order(StringComparer.Ordinal).ToArray();
    }

    public void Retire()
    {
        try
        {
            foreach (var backend in Backends) backend.Executor.Reload();
        }
        finally { _sharedReader.Clear(); }
    }

    public (TargetRuntime? Target, TargetRuntime? Other) Authorize(string tool, IDictionary<string, JsonElement>? args) =>
        Authorize(ToolPolicy.For(tool), args);

    internal (TargetRuntime? Target, TargetRuntime? Other) Authorize(ToolPolicy operation, IDictionary<string, JsonElement>? args)
    {
        string Required(string field) => args != null && args.TryGetValue(field, out var value) &&
            value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()! : throw V4Config.Invalid($"Explicit '{field}' is required.");

        if (!Config.ToolGroups.Contains(operation.Group))
            throw Denied(operation.Group == "fastreport" ? "FastReport is disabled." : "The tool group is disabled.");
        if (operation.Target == TargetKind.Offline) return (null, null);
        var connection = Required("connection");
        if (!Config.Connections.ContainsKey(connection)) throw V4Config.Invalid("Unknown connection.");
        if (operation.Target == TargetKind.Connection) return (null, null);

        var selected = Lookup(connection, Required("database"));
        var policy = selected.Options.Policy;
        if (!policy.Has(operation.Required)) throw Denied($"Tool '{operation.Name}' requires {operation.Required}.");
        switch (operation.Check)
        {
            case Preflight.Deployment when !policy.HasAnyDeployment:
                throw new SqlMcpException(ErrorCodes.DeploymentNotAllowed,
                    "This database does not permit deployment or deployment previews.");
            case Preflight.DataChange when (policy.Permissions &
                (SqlPermission.Insert | SqlPermission.Update | SqlPermission.Delete)) == 0:
                throw Denied("This database does not permit data changes.");
            case Preflight.Batch when !policy.AllowTempBatch:
                throw Denied("Diagnostic batches are disabled.");
            case Preflight.DeploymentSet when args != null && args.TryGetValue("configPatches", out var patches)
                && (patches.ValueKind != JsonValueKind.Array || patches.GetArrayLength() != 0):
                policy.RequireLowCode();
                break;
        }
        if (operation.Group == "lowcode") policy.RequireLowCode();
        if (operation.Target != TargetKind.Pair) return (selected, null);
        var other = Lookup(Required("otherConnection"), Required("otherDatabase"));
        if (!other.Options.Policy.Has(operation.Required))
            throw Denied("VIEW DEFINITION is required on both targets.");
        return (selected, other);
    }

    private static SqlMcpException Denied(string reason) => new(ErrorCodes.SqlGuardRejected, reason);
}
