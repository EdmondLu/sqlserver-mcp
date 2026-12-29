using System.Collections.Frozen;
using System.Collections.Immutable;
using SqlServerMcp.Configuration;

namespace SqlServerMcp.Core;

internal readonly record struct TargetId(string Connection, string Database);

// No credential material, driver objects or mutable editor settings in a compiled endpoint.
internal sealed record SqlEndpoint(
    TargetId Id, string Server, string CredentialId, bool Encrypt, bool TrustServerCertificate,
    string ApplicationIntent, int ConnectTimeoutSeconds, int CommandTimeoutSeconds)
{
    internal static SqlEndpoint Create(TargetId id, string server, string credentialId,
        ConnectionOptions driver, LimitOptions limits) =>
        new(id, server, credentialId, driver.Encrypt, driver.TrustServerCertificate,
            driver.ApplicationIntent, limits.ConnectTimeoutSeconds, limits.CommandTimeoutSeconds);
}

internal sealed record CompiledTarget(
    SqlEndpoint Endpoint,
    FrozenDictionary<string, DatabasePolicy> ConnectionPolicies,
    bool AllowDmvQueries, bool AllowServerLevelDmv, bool AllowCrossDatabase,
    ImmutableArray<string> LinkedReadServers)
{
    public TargetId Id => Endpoint.Id;
    public DatabasePolicy Policy => ConnectionPolicies[Id.Database];
}

internal static class ConfigCompiler
{
    // Preserve declaration order for discovery. A policy index belongs to exactly one logical
    // connection, including when two connections use the same address or credential.
    internal static ImmutableArray<CompiledTarget> Compile(V4Config config)
    {
        var profiles = config.ValidateAndResolveProfiles();
        var lowCode = config.ToolGroups.Contains("lowcode");
        var result = ImmutableArray.CreateBuilder<CompiledTarget>();
        foreach (var (name, connection) in config.Connections)
        {
            var policies = connection.Databases.ToFrozenDictionary(pair => pair.Key, pair =>
            {
                var binding = pair.Value;
                return new DatabasePolicy(binding.Profile, profiles[binding.Profile],
                    lowCode ? binding.Extensions : []);
            }, StringComparer.Ordinal);

            foreach (var database in connection.Databases.Keys)
            {
                var profile = profiles[policies[database].ProfileId];
                var endpoint = SqlEndpoint.Create(new TargetId(name, database), connection.Server,
                    connection.CredentialId, connection.Driver, config.Limits);
                result.Add(new CompiledTarget(endpoint, policies, profile.AllowDmvQueries,
                    profile.AllowServerLevelDmv, profile.AllowCrossDatabase, [.. profile.LinkedReadServers]));
            }
        }
        return result.DrainToImmutable();
    }
}
