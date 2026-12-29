using System.Collections.Frozen;
using System.Collections.Immutable;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Core;

internal readonly record struct TargetId(string Connection, string Database);

// No credential material, driver objects or mutable editor settings in a compiled endpoint.
internal sealed record SqlEndpoint(
    TargetId Id, string Server, string CredentialId, bool Encrypt, bool TrustServerCertificate,
    string ApplicationIntent, int ConnectTimeoutSeconds, int CommandTimeoutSeconds);

internal sealed class RuntimePaths(string root)
{
    public string LogDirectory { get; } = Path.Combine(root, "logs");
    public string CacheDirectory { get; } = Path.Combine(root, "cache");
    public string TempDirectory { get; } = Path.Combine(root, "tmp");
}

internal sealed record CompiledConnection(string Description, ImmutableArray<string> Tags, string CredentialId);
internal sealed record CompiledLogging(bool LogSql, int MaxFileSizeMb, int MaxRetainedFiles);

internal sealed record CompiledCatalog(
    ImmutableArray<CompiledTarget> Targets,
    FrozenDictionary<string, CompiledConnection> Connections,
    ImmutableArray<string> ToolGroups,
    CompiledLogging Logging,
    OfflineResponse Offline);

internal sealed class CompiledTarget(
    SqlEndpoint endpoint, FrozenDictionary<string, DatabasePolicy> policies,
    OfflineResponse response, string configPath, RuntimePaths runtime, string backupDirectory) : IResponseContext
{
    public SqlEndpoint Endpoint { get; } = endpoint;
    public TargetId Id => Endpoint.Id;
    public string ConnectionName => Id.Connection;
    public string Database => Id.Database;
    public string Server => Endpoint.Server;

    // This index authorizes qualified SQL references only. Opening a session is always
    // bound to Endpoint. A missing local policy is an invalid target even for a probe.
    public FrozenDictionary<string, DatabasePolicy> ConnectionPolicies { get; } = policies;
    public DatabasePolicy Policy { get; } = policies.GetValueOrDefault(endpoint.Id.Database)
        ?? throw V4Config.Invalid("The bound database requires an explicit policy.");

    public ExecutionLimits Limits { get; } = response.Limits;
    public string Format { get; } = response.Format;
    public string ConfigPath { get; } = configPath;
    public RuntimePaths Runtime { get; } = runtime;
    public string BackupDirectory { get; } = backupDirectory;

    // A qualifier can confirm the target but can never select a different one.
    internal string RequireDatabase(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return Database;
        var candidate = MetadataIdentifier.NormalizeIdentifier(requested);
        if (candidate.Equals(Database, StringComparison.OrdinalIgnoreCase)) return Database;

        throw new SqlMcpException(ErrorCodes.ConfigInvalid,
            $"Database '{candidate}' does not match the bound target '{Database}'.",
            detail: $"database={Database}",
            hint: "Pass a matching database qualifier or select the intended target explicitly.");
    }

    internal string RequireDeployment(string? database)
    {
        if (!Policy.HasAnyDeployment)
            throw new SqlMcpException(ErrorCodes.DeploymentNotAllowed,
                "This database does not permit deployment or deployment previews.");
        if (string.IsNullOrWhiteSpace(database))
            throw new SqlMcpException(ErrorCodes.ConfigInvalid,
                "Explicit target 'database' is required for T-SQL deployment.");
        return RequireDatabase(database);
    }
}

internal static class ConfigCompiler
{
    // Preserve declaration order for discovery. A policy index belongs to exactly one logical
    // connection, including when two connections use the same address or credential.
    internal static CompiledCatalog Compile(V4Config config, string configPath)
    {
        var profiles = config.ValidateAndResolveProfiles();
        var root = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        var runtime = new RuntimePaths(root);
        var limits = new ExecutionLimits(config.Limits);
        var response = new OfflineResponse(config.Response.Format, limits);
        var logging = new CompiledLogging(config.Logging.LogSql, config.Logging.MaxFileSizeMb, config.Logging.MaxRetainedFiles);
        var lowCode = config.ToolGroups.Contains("lowcode");
        var result = ImmutableArray.CreateBuilder<CompiledTarget>();
        var connections = new Dictionary<string, CompiledConnection>(StringComparer.Ordinal);
        foreach (var (name, connection) in config.Connections)
        {
            connections.Add(name, new(connection.Description, [.. connection.Tags], connection.CredentialId));
            var backupDirectory = Path.Combine(runtime.LogDirectory, "module-backups", name);
            var policies = connection.Databases.ToFrozenDictionary(pair => pair.Key, pair =>
            {
                var binding = pair.Value;
                return new DatabasePolicy(binding.Profile, profiles[binding.Profile],
                    lowCode ? binding.Extensions : []);
            }, StringComparer.Ordinal);

            var driver = connection.Driver;
            foreach (var database in connection.Databases.Keys)
            {
                var endpoint = new SqlEndpoint(new TargetId(name, database), connection.Server,
                    connection.CredentialId, driver.Encrypt, driver.TrustServerCertificate, driver.ApplicationIntent,
                    limits.ConnectTimeoutSeconds, limits.CommandTimeoutSeconds);
                result.Add(new CompiledTarget(endpoint, policies, response, configPath, runtime, backupDirectory));
            }
        }
        return new CompiledCatalog(result.DrainToImmutable(), connections.ToFrozenDictionary(StringComparer.Ordinal),
            [.. config.ToolGroups], logging, response);
    }
}
