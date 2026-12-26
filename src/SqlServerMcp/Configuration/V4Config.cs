using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Configuration;

public sealed class DatabaseBinding
{
    public string Profile { get; init; } = "readonly";
    public string[] Extensions { get; init; } = [];
}

public sealed class ConnectionDefinition
{
    public required string Server { get; init; }
    public required string CredentialId { get; init; }
    public string Description { get; init; } = "";
    public string[] Tags { get; init; } = [];
    public ConnectionOptions Driver { get; init; } = new();
    public required Dictionary<string, DatabaseBinding> Databases { get; init; }
}

public sealed class V4Config
{
    public required int ConfigVersion { get; init; }
    public string[] ToolGroups { get; init; } = ["core"];
    public LimitOptions Limits { get; init; } = new();
    public LoggingOptions Logging { get; init; } = new();
    public ResponseOptions Response { get; init; } = new();
    public Dictionary<string, PermissionProfile> Profiles { get; init; } = new();
    public required Dictionary<string, ConnectionDefinition> Connections { get; init; }

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        WriteIndented = true,
        MaxDepth = 32
    };

    internal static SqlMcpException Invalid(string reason) => new(ErrorCodes.ConfigInvalid, reason);
    public static V4Config Empty() => new() { ConfigVersion = 1, Connections = new() };
    public static bool SimpleIdentifier(string? s) => s is { Length: > 0 and <= 128 } &&
        Regex.IsMatch(s, @"\A[\p{L}_][\p{L}\p{N}_]*\z", RegexOptions.CultureInvariant);
    public static bool ValidId(string? id) => id is { Length: > 0 and <= 64 } &&
        Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9_.-]*\z", RegexOptions.CultureInvariant);

    public static V4Config Parse(ReadOnlySpan<byte> bytes)
    {
        try
        {
            if (bytes.StartsWith(System.Text.Encoding.UTF8.Preamble)) bytes = bytes[3..];
            var config = JsonSerializer.Deserialize<V4Config>(bytes, JsonOptions) ??
                throw Invalid("Configuration is empty.");
            config.Validate();
            return config;
        }
        catch (JsonException e)
        {
            throw Invalid($"Invalid v4 JSON at line {(e.LineNumber ?? 0) + 1}. Check required fields, duplicate keys and field types.");
        }
    }

    public void Validate()
    {
        if (ConfigVersion != 1) throw Invalid("Expected configVersion 1.");
        CheckSet(ToolGroups, ["core", "lowcode", "fastreport"], "toolGroups");
        if (!ToolGroups.Contains("core")) throw Invalid("The core tool group is required.");
        var normalized = JsonSerializer.Deserialize<LimitOptions>(JsonSerializer.Serialize(Limits))!;
        normalized.Normalize();
        if (JsonSerializer.Serialize(normalized) != JsonSerializer.Serialize(Limits))
            throw Invalid("Invalid limits. Check timeout and row/size ranges.");
        if (Logging.MaxFileSizeMb is < 1 or > 100 || Logging.MaxRetainedFiles is < 1 or > 100)
            throw Invalid("Invalid logging limits.");
        if (Response.Format is not ("content_json" or "structured_only" or "dual"))
            throw Invalid("Invalid response format.");
        var profiles = ResolveProfiles();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, connection) in Connections)
        {
            if (!ValidId(name) || !seen.Add(name) || connection is null)
                throw Invalid("Invalid or duplicate connection ID.");
            if (string.IsNullOrWhiteSpace(connection.Server) || connection.Server.Length > 256 ||
                connection.Server.Any(c => c == ';' || c == '=' || char.IsControl(c)) ||
                !ValidId(connection.CredentialId) || connection.Tags.Any(string.IsNullOrWhiteSpace) ||
                connection.Driver.ApplicationIntent is not ("ReadWrite" or "ReadOnly"))
                throw Invalid($"Invalid server, credential ID, driver or tags on '{name}'.");
            if (connection.Databases.Count == 0) throw Invalid($"No database listed for '{name}'.");
            var dbNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (db, binding) in connection.Databases)
            {
                if (string.IsNullOrWhiteSpace(db) || db.Length > 128 || db != db.Trim() ||
                    db.Any(c => char.IsControl(c) || "[]:;".Contains(c)) ||
                    SecurityOptions.SystemDatabases.Contains(db) || !dbNames.Add(db) || binding is null)
                    throw Invalid($"Invalid, duplicate or system database on '{name}'.");
                if (!profiles.ContainsKey(binding.Profile))
                    throw Invalid($"Unknown profile on '{name}/{db}'.");
                CheckSet(binding.Extensions, ["dep", "dyncui"], "database extensions");
            }
        }
    }

    private static void CheckSet(string[] items, string[] allowed, string field)
    {
        if (items.Any(x => !allowed.Contains(x)) || items.Distinct().Count() != items.Length)
            throw Invalid($"Invalid or duplicate {field}.");
    }

    internal IReadOnlyDictionary<string, PermissionProfile> ResolveProfiles()
    {
        var profiles = new Dictionary<string, PermissionProfile>(PermissionProfile.Builtins(), StringComparer.Ordinal);
        var seen = new HashSet<string>(profiles.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, profile) in Profiles)
        {
            if (!ValidId(id) || !seen.Add(id) || profile is null)
                throw Invalid("Invalid, duplicate or reserved profile ID.");
            _ = new DatabasePolicy(id, profile, []);
            profiles.Add(id, profile);
        }
        return profiles;
    }

    internal IEnumerable<SqlServerMcpOptions> Targets(string configPath)
    {
        Validate();
        var profiles = ResolveProfiles();
        var root = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        foreach (var (id, connection) in Connections)
        {
            var policies = connection.Databases.ToDictionary(x => x.Key,
                x => new DatabasePolicy(x.Value.Profile, profiles[x.Value.Profile],
                    ToolGroups.Contains("lowcode") ? x.Value.Extensions : []), StringComparer.Ordinal);
            foreach (var (db, policy) in policies)
            {
                var profile = profiles[policy.ProfileId];
                var deployment = new DeploymentOptions
                {
                    AllowModuleDeployment = policy.HasAnyDeployment,
                    AllowAdditiveTableDdl = (policy.Permissions & DatabasePolicy.TableMask) != 0,
                    WritableDatabases = policy.HasAnyDeployment ? [db] : [],
                    AllowedSchemas = policy.AllowedSchemas,
                    BackupDirectory = Path.Combine("logs", "module-backups", id)
                };
                deployment.NormalizeAndValidate(root, [db], false);
                yield return new SqlServerMcpOptions
                {
                    ConnectionName = id,
                    Policy = policy,
                    Server = connection.Server,
                    Database = db,
                    AllowedDatabases = [db],
                    CredentialTarget = connection.CredentialId,
                    Connection = connection.Driver,
                    Limits = Limits,
                    Logging = Logging,
                    Response = Response,
                    Deployment = deployment,
                    ConfigPath = configPath,
                    Runtime = new RuntimeOptions().Resolve(root),
                    TextSearch = LowCodeCatalog.Build(policy.Extensions),
                    Security = new SecurityOptions
                    {
                        AllowDmvQueries = profile.AllowDmvQueries,
                        AllowServerLevelDmv = profile.AllowServerLevelDmv,
                        AllowCrossDatabase = profile.AllowCrossDatabase,
                        LinkedReadServers = profile.LinkedReadServers,
                        CrossDatabasePolicies = policies
                    }
                };
            }
        }
    }
}
