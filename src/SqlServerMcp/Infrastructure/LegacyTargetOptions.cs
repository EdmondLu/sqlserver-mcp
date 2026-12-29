using SqlServerMcp.Configuration;
using SqlServerMcp.Core;

namespace SqlServerMcp.Infrastructure;

// One-way projection for the remaining tools. Never build a second catalog or derive policy here.
internal static class LegacyTargetOptions
{
    internal static SqlServerMcpOptions ToOptions(this CompiledTarget target, V4Config config, string configPath)
    {
        var root = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        var (connection, database) = target.Id;
        var policy = target.Policy;
        var deployment = new DeploymentOptions
        {
            AllowModuleDeployment = policy.HasAnyDeployment,
            AllowAdditiveTableDdl = (policy.Permissions & DatabasePolicy.TableMask) != 0,
            WritableDatabases = policy.HasAnyDeployment ? [database] : [],
            AllowedSchemas = [.. policy.AllowedSchemas],
            BackupDirectory = Path.Combine("logs", "module-backups", connection)
        };
        deployment.NormalizeAndValidate(root, [database], false);
        return new SqlServerMcpOptions
        {
            ConnectionName = connection,
            Policy = policy,
            Server = target.Endpoint.Server,
            Database = database,
            AllowedDatabases = [database],
            CredentialTarget = target.Endpoint.CredentialId,
            Connection = new ConnectionOptions
            {
                Encrypt = target.Endpoint.Encrypt,
                TrustServerCertificate = target.Endpoint.TrustServerCertificate,
                ApplicationIntent = target.Endpoint.ApplicationIntent
            },
            Limits = config.Limits,
            Logging = config.Logging,
            Response = config.Response,
            Deployment = deployment,
            ConfigPath = configPath,
            Runtime = new RuntimeOptions().Resolve(root),
            TextSearch = LowCodeCatalog.Build(policy.Extensions),
            Security = new SecurityOptions
            {
                AllowDmvQueries = target.AllowDmvQueries,
                AllowServerLevelDmv = target.AllowServerLevelDmv,
                AllowCrossDatabase = target.AllowCrossDatabase,
                LinkedReadServers = [.. target.LinkedReadServers],
                CrossDatabasePolicies = target.ConnectionPolicies
            }
        };
    }
}
