using System.Text.Json;
using System.Text.Json.Serialization;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Configuration;

public sealed class SqlServerMcpOptions
{
    public required string Server { get; init; }

    public required string Database { get; init; }

    // The alias is used only at the MCP boundary, never in SQL identifiers or Initial Catalog.
    public string? RoutePrefix { get; init; }

    internal string DatabaseRoute(string database)
        => RoutePrefix is null ? database : $"{RoutePrefix}:{database}";

    internal string UnwrapRoute(string value)
    {
        var normalized = NormalizeIdentifier(value);
        return RoutePrefix is not null && normalized.StartsWith(RoutePrefix + ":", StringComparison.OrdinalIgnoreCase)
            ? normalized[(RoutePrefix.Length + 1)..]
            : value;
    }

    public string[] AllowedDatabases { get; set; } = [];

    public required string CredentialTarget { get; init; }

    public LimitOptions Limits { get; init; } = new();

    public SecurityOptions Security { get; init; } = new();

    public TextSearchOptions TextSearch { get; init; } = new();

    public CompareOptions Compare { get; init; } = new();

    public LoggingOptions Logging { get; init; } = new();

    public ConnectionOptions Connection { get; init; } = new();

    public DeploymentOptions Deployment { get; init; } = new();

    public ResponseOptions Response { get; set; } = new();

    public RuntimeOptions Runtime { get; private set; } = new();

    [JsonIgnore]
    public string ConfigPath { get; private set; } = string.Empty;

    public static SqlServerMcpOptions Load(string configPath)
    {
        if (!File.Exists(configPath))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigNotFound,
                "SQL Server MCP config file was not found.",
                configPath,
                "Create sqlserver_mcp.json or pass --config with an absolute path.");
        }

        var json = File.ReadAllText(configPath);
        var options = JsonSerializer.Deserialize<SqlServerMcpOptions>(
            json,
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });

        if (options is null)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Config file is empty or invalid JSON.");
        }

        options.ConfigPath = Path.GetFullPath(configPath);
        options.Runtime = options.Runtime.Resolve(Path.GetDirectoryName(options.ConfigPath)!);
        options.Validate();
        return options;
    }

    private void Validate()
    {
        if (string.IsNullOrWhiteSpace(Server))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Config field 'server' is required.");
        }

        if (string.IsNullOrWhiteSpace(Database))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Config field 'database' is required.");
        }

        if (string.IsNullOrWhiteSpace(CredentialTarget))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Config field 'credentialTarget' is required.");
        }

        if (!Security.AllowSystemDatabases && SecurityOptions.SystemDatabases.Contains(Database))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                $"Database '{Database}' is blocked by allowSystemDatabases=false.");
        }

        AllowedDatabases = GetEffectiveAllowedDatabases();
        if (!Security.AllowSystemDatabases)
        {
            var blocked = AllowedDatabases.FirstOrDefault(SecurityOptions.SystemDatabases.Contains);
            if (blocked is not null)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    $"Database '{blocked}' is blocked by allowSystemDatabases=false.");
            }
        }

        Limits.Normalize();
        TextSearch.Normalize();
        Compare.Normalize();
        Logging.Normalize();
        Response ??= new ResponseOptions();
        Response.Normalize();
        Deployment.NormalizeAndValidate(
            string.IsNullOrWhiteSpace(ConfigPath) ? AppContext.BaseDirectory : Path.GetDirectoryName(ConfigPath)!,
            AllowedDatabases,
            Security.AllowSystemDatabases);
    }

    public string[] GetEffectiveAllowedDatabases()
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(Database))
        {
            var primary = UnwrapIdentifier(Database);
            if (seen.Add(primary))
            {
                list.Add(primary);
            }
        }

        if (AllowedDatabases is not null)
        {
            foreach (var candidate in AllowedDatabases)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    continue;
                }

                var normalized = UnwrapIdentifier(candidate);
                if (!string.IsNullOrWhiteSpace(normalized) && seen.Add(normalized))
                {
                    list.Add(normalized);
                }
            }
        }

        return list.ToArray();
    }

    public string ResolveAllowedDatabase(string? requestedDatabase, string? ambientDatabase = null)
    {
        var candidate = !string.IsNullOrWhiteSpace(requestedDatabase)
            ? UnwrapIdentifier(requestedDatabase)
            : !string.IsNullOrWhiteSpace(ambientDatabase)
                ? UnwrapIdentifier(ambientDatabase)
                : UnwrapIdentifier(Database);

        var allowed = GetEffectiveAllowedDatabases();
        var match = allowed.FirstOrDefault(db => db.Equals(candidate, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            return match;
        }

        throw new SqlMcpException(
            ErrorCodes.ConfigInvalid,
            $"Database '{candidate}' is not in allowedDatabases.",
            $"allowedDatabases={string.Join(", ", allowed)}",
            "Pass an allowed database name or add it to allowedDatabases in the MCP config file.");
    }

    public string ResolveWritableDatabase(string? requestedDatabase)
    {
        if (!Deployment.IsEnabled)
        {
            throw new SqlMcpException(
                ErrorCodes.DeploymentNotAllowed,
                "Controlled T-SQL deployment is disabled for this MCP instance.",
                "deployment.allowModuleDeployment=false",
                "Use the designated test/development MCP instance where deployment.allowModuleDeployment=true.");
        }

        if (string.IsNullOrWhiteSpace(requestedDatabase))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Explicit target 'database' is required for T-SQL deployment.",
                $"writableDatabases={string.Join(", ", Deployment.WritableDatabases)}",
                "Pass an explicit database name from deployment.writableDatabases.");
        }

        var candidate = UnwrapIdentifier(requestedDatabase);
        var allowedMatch = ResolveAllowedDatabase(candidate);
        var writableMatch = Deployment.WritableDatabases.FirstOrDefault(
            db => db.Equals(allowedMatch, StringComparison.OrdinalIgnoreCase));
        if (writableMatch is not null)
        {
            return writableMatch;
        }

        throw new SqlMcpException(
            ErrorCodes.DeploymentNotAllowed,
            $"Database '{allowedMatch}' is read-only under MCP deployment policy.",
            $"writableDatabases={string.Join(", ", Deployment.WritableDatabases)}",
            "Target only an explicitly whitelisted test/development database in deployment.writableDatabases.");
    }

    public (string Database, string Schema, string Name) ResolveQualifiedObject(
        string? explicitDatabase,
        string? schema,
        string name,
        string defaultSchema = "dbo",
        string? ambientDatabase = null)
    {
        var (resolvedDb, resolvedSchema, resolvedName) = ResolveOptionalQualifiedObject(
            explicitDatabase,
            schema,
            name,
            ambientDatabase);
        return (
            resolvedDb,
            string.IsNullOrWhiteSpace(resolvedSchema) ? defaultSchema : resolvedSchema,
            resolvedName);
    }

    public (string Database, string? Schema, string Name) ResolveOptionalQualifiedObject(
        string? explicitDatabase,
        string? schema,
        string name,
        string? ambientDatabase = null)
    {
        string? dbFromQualifier = null;
        var effectiveSchema = string.IsNullOrWhiteSpace(schema) ? null : schema.Trim();
        var effectiveName = name?.Trim() ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(effectiveSchema))
        {
            var schemaParts = SplitMultipartIdentifier(effectiveSchema);
            if (schemaParts.Length == 1)
            {
                effectiveSchema = schemaParts[0];
            }
            else if (schemaParts.Length == 2)
            {
                if (string.IsNullOrWhiteSpace(schemaParts[0]) || string.IsNullOrWhiteSpace(schemaParts[1]))
                {
                    throw new SqlMcpException(
                        ErrorCodes.ConfigInvalid,
                        $"Malformed schema qualifier '{schema}'.",
                        schema);
                }

                dbFromQualifier = schemaParts[0];
                effectiveSchema = schemaParts[1];
            }
            else if (schemaParts.Length > 2)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    $"Schema qualifier '{schema}' may contain at most database.schema.",
                    schema);
            }
        }

        if (!string.IsNullOrWhiteSpace(effectiveName))
        {
            var nameParts = SplitMultipartIdentifier(effectiveName);
            if (nameParts.Length == 1)
            {
                effectiveName = nameParts[0];
            }
            else if (nameParts.Length == 2)
            {
                if (string.IsNullOrWhiteSpace(nameParts[0]) || string.IsNullOrWhiteSpace(nameParts[1]))
                {
                    throw new SqlMcpException(
                        ErrorCodes.ConfigInvalid,
                        $"Malformed object reference '{name}'.",
                        name);
                }

                ThrowIfExplicitSchemaConflicts(effectiveSchema, nameParts[0], name);
                effectiveSchema = nameParts[0];
                effectiveName = nameParts[1];
            }
            else if (nameParts.Length == 3)
            {
                if (string.IsNullOrWhiteSpace(nameParts[0]) || string.IsNullOrWhiteSpace(nameParts[2]))
                {
                    throw new SqlMcpException(
                        ErrorCodes.ConfigInvalid,
                        $"Malformed three-part object reference '{name}'.",
                        name);
                }

                if (!string.IsNullOrWhiteSpace(dbFromQualifier)
                    && !dbFromQualifier.Equals(nameParts[0], StringComparison.OrdinalIgnoreCase))
                {
                    throw new SqlMcpException(
                        ErrorCodes.ConfigInvalid,
                        $"Conflicting database qualifiers '{dbFromQualifier}' and '{nameParts[0]}'.",
                        name);
                }

                if (!string.IsNullOrWhiteSpace(nameParts[1]))
                {
                    ThrowIfExplicitSchemaConflicts(effectiveSchema, nameParts[1], name);
                    effectiveSchema = nameParts[1];
                }

                dbFromQualifier = nameParts[0];
                effectiveName = nameParts[2];
            }
            else if (nameParts.Length > 3)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    $"Object reference '{name}' exceeds three-part database.schema.object qualification.",
                    name,
                    "Linked-server or four-part object names are not supported.");
            }
        }

        if (!string.IsNullOrWhiteSpace(explicitDatabase)
            && !string.IsNullOrWhiteSpace(dbFromQualifier)
            && !UnwrapIdentifier(explicitDatabase).Equals(dbFromQualifier, StringComparison.OrdinalIgnoreCase))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                $"Conflicting database parameter '{explicitDatabase}' and object qualifier '{dbFromQualifier}'.",
                name);
        }

        var resolvedDatabase = ResolveAllowedDatabase(dbFromQualifier ?? explicitDatabase, ambientDatabase);
        return (resolvedDatabase, effectiveSchema, effectiveName);
    }

    private static string[] SplitMultipartIdentifier(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return [];
        }

        var parts = new List<string>(3);
        var index = 0;
        while (true)
        {
            while (index < trimmed.Length && char.IsWhiteSpace(trimmed[index]))
            {
                index++;
            }

            if (index < trimmed.Length && trimmed[index] == '[')
            {
                index++;
                var sb = new System.Text.StringBuilder();
                var closed = false;
                while (index < trimmed.Length)
                {
                    if (trimmed[index] == ']')
                    {
                        if (index + 1 < trimmed.Length && trimmed[index + 1] == ']')
                        {
                            sb.Append(']');
                            index += 2;
                            continue;
                        }

                        index++;
                        closed = true;
                        break;
                    }

                    sb.Append(trimmed[index]);
                    index++;
                }

                if (!closed)
                {
                    throw new SqlMcpException(
                        ErrorCodes.ConfigInvalid,
                        $"Malformed bracketed identifier in '{value}'.",
                        value);
                }

                while (index < trimmed.Length && char.IsWhiteSpace(trimmed[index]))
                {
                    index++;
                }

                if (index < trimmed.Length && trimmed[index] != '.')
                {
                    throw new SqlMcpException(
                        ErrorCodes.ConfigInvalid,
                        $"Malformed bracketed identifier in '{value}'.",
                        value);
                }

                parts.Add(sb.ToString().Trim());
            }
            else
            {
                var start = index;
                while (index < trimmed.Length && trimmed[index] != '.')
                {
                    if (trimmed[index] == '[' || trimmed[index] == ']')
                    {
                        throw new SqlMcpException(
                            ErrorCodes.ConfigInvalid,
                            $"Malformed bracketed identifier in '{value}'.",
                            value);
                    }

                    index++;
                }

                parts.Add(trimmed[start..index].Trim());
            }

            if (index >= trimmed.Length)
            {
                break;
            }

            // Current character is '.'; consume and parse next segment (even if empty).
            index++;
        }

        return parts.ToArray();
    }

    private static string UnwrapIdentifier(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']')
        {
            return trimmed[1..^1].Replace("]]", "]", StringComparison.Ordinal).Trim();
        }

        return trimmed;
    }

    internal static string NormalizeIdentifier(string value)
    {
        return UnwrapIdentifier(value);
    }

    private static void ThrowIfExplicitSchemaConflicts(string? effectiveSchema, string qualifiedSchema, string? rawName)
    {
        if (string.IsNullOrWhiteSpace(effectiveSchema))
        {
            return;
        }

        var unwrappedExplicit = UnwrapIdentifier(effectiveSchema);
        var unwrappedQualified = UnwrapIdentifier(qualifiedSchema);
        if (unwrappedExplicit.Equals("dbo", StringComparison.OrdinalIgnoreCase)
            || unwrappedExplicit.Equals(unwrappedQualified, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        throw new SqlMcpException(
            ErrorCodes.ConfigInvalid,
            $"Conflicting schema parameter '{effectiveSchema}' and object qualifier '{qualifiedSchema}'.",
            rawName,
            "Omit the schema parameter or pass the matching schema.");
    }
}

public sealed class LimitOptions
{
    public int DefaultLimit { get; set; } = 50;

    public int MaxRows { get; set; } = 500;

    public int MaxResultMb { get; set; } = 5;

    public int MaxTextLength { get; set; } = 1000;

    public int MaxLobMb { get; set; } = 50;

    public int MaxLobChunkSize { get; set; } = 262_144;

    public int LockTimeoutMs { get; set; } = 5000;

    public int CommandTimeoutSeconds { get; set; } = 20;

    public int MaxCommandTimeoutSeconds { get; set; } = 60;

    public int ConnectTimeoutSeconds { get; set; } = 10;

    public void Normalize()
    {
        DefaultLimit = Math.Clamp(DefaultLimit, 1, 500);
        MaxRows = Math.Clamp(MaxRows, 1, 5000);
        MaxResultMb = Math.Clamp(MaxResultMb, 1, 100);
        MaxTextLength = Math.Clamp(MaxTextLength, 100, 100_000);
        MaxLobMb = Math.Clamp(MaxLobMb, 1, 512);
        MaxLobChunkSize = Math.Clamp(MaxLobChunkSize, 1024, 1_048_576);
        LockTimeoutMs = Math.Clamp(LockTimeoutMs, 1, 60_000);
        CommandTimeoutSeconds = Math.Clamp(CommandTimeoutSeconds, 1, 300);
        MaxCommandTimeoutSeconds = Math.Clamp(MaxCommandTimeoutSeconds, CommandTimeoutSeconds, 300);
        ConnectTimeoutSeconds = Math.Clamp(ConnectTimeoutSeconds, 1, 60);
    }

    public int ClampRows(int? requested)
    {
        if (requested is null or <= 0)
        {
            return Math.Min(DefaultLimit, MaxRows);
        }

        return Math.Clamp(requested.Value, 1, MaxRows);
    }
}

public sealed class SecurityOptions
{
    public static readonly HashSet<string> SystemDatabases = new(StringComparer.OrdinalIgnoreCase)
    {
        "master",
        "model",
        "msdb",
        "tempdb"
    };

    public bool AllowDmvQueries { get; set; } = true;

    public bool AllowServerLevelDmv { get; set; }

    public bool AllowCrossDatabase { get; set; }

    public bool AllowSystemDatabases { get; set; }
}

public sealed class TextSearchOptions
{
    public TextSearchTargetOptions[] Targets { get; set; } = [];

    public int SnippetLength { get; set; } = 240;

    public void Normalize()
    {
        SnippetLength = Math.Clamp(SnippetLength, 80, 1000);
        Targets = Targets
            .Where(target => target is not null)
            .Select(target =>
            {
                target.Normalize();
                return target;
            })
            .ToArray();
    }
}

public sealed class TextSearchTargetOptions
{
    public string Profile { get; set; } = "default";

    public string Schema { get; set; } = "dbo";

    public string Table { get; set; } = string.Empty;

    public string TextColumn { get; set; } = string.Empty;

    public string? KeyColumn { get; set; }

    public string? NameColumn { get; set; }

    public string[] LabelColumns { get; set; } = [];

    public string? CreatedAtColumn { get; set; }

    public string? UpdatedAtColumn { get; set; }

    public string? CreatedByColumn { get; set; }

    public string? UpdatedByColumn { get; set; }

    public string? ContentKind { get; set; }

    public string? ContentKindColumn { get; set; }

    public bool Enabled { get; set; } = true;

    public void Normalize()
    {
        LabelColumns = LabelColumns
            .Where(column => !string.IsNullOrWhiteSpace(column))
            .Select(column => column.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToArray();

        ContentKind = string.IsNullOrWhiteSpace(ContentKind)
            ? null
            : ContentKind.Trim();
    }
}

public sealed class CompareOptions
{
    public string[] RepoExcludePatterns { get; set; } = [];

    public void Normalize()
    {
        RepoExcludePatterns = RepoExcludePatterns
            .Where(pattern => !string.IsNullOrWhiteSpace(pattern))
            .Select(pattern => pattern.Trim().Replace('\\', '/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(100)
            .ToArray();
    }
}

public sealed class LoggingOptions
{
    public bool LogSql { get; set; }

    public int MaxFileSizeMb { get; set; } = 10;

    public int MaxRetainedFiles { get; set; } = 7;

    public void Normalize()
    {
        MaxFileSizeMb = Math.Clamp(MaxFileSizeMb, 1, 100);
        MaxRetainedFiles = Math.Clamp(MaxRetainedFiles, 1, 100);
    }
}

public sealed class ConnectionOptions
{
    public bool Encrypt { get; set; } = true;

    public bool TrustServerCertificate { get; set; }

    public string ApplicationIntent { get; set; } = "ReadOnly";
}

public sealed class DeploymentOptions
{
    public bool AllowModuleDeployment { get; set; }

    public bool AllowAdditiveTableDdl { get; set; }

    public string[] WritableDatabases { get; set; } = [];

    public string[] AllowedSchemas { get; set; } = ["dbo"];

    public string BackupDirectory { get; set; } = "logs/module-backups";

    [JsonIgnore]
    public string ResolvedBackupDirectory { get; private set; } = string.Empty;

    [JsonIgnore]
    public bool IsEnabled => AllowModuleDeployment && WritableDatabases.Length > 0;

    public void NormalizeAndValidate(string baseDirectory, IReadOnlyCollection<string> allowedDatabases, bool allowSystemDatabases)
    {
        WritableDatabases = (WritableDatabases ?? [])
            .Where(db => !string.IsNullOrWhiteSpace(db))
            .Select(SqlServerMcpOptions.NormalizeIdentifier)
            .Where(db => !string.IsNullOrWhiteSpace(db))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var normalizedSchemas = (AllowedSchemas ?? [])
            .Where(schema => !string.IsNullOrWhiteSpace(schema))
            .Select(SqlServerMcpOptions.NormalizeIdentifier)
            .Where(schema => !string.IsNullOrWhiteSpace(schema))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        AllowedSchemas = normalizedSchemas.Length > 0 ? normalizedSchemas : ["dbo"];

        var backupDir = string.IsNullOrWhiteSpace(BackupDirectory) ? "logs/module-backups" : BackupDirectory.Trim();
        ResolvedBackupDirectory = Path.IsPathFullyQualified(backupDir)
            ? backupDir
            : Path.GetFullPath(Path.Combine(baseDirectory, backupDir));

        if (!AllowModuleDeployment)
        {
            return;
        }

        if (WritableDatabases.Length == 0)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Config field 'deployment.writableDatabases' must contain at least one database when 'deployment.allowModuleDeployment' is true.");
        }

        foreach (var writableDb in WritableDatabases)
        {
            if (!allowSystemDatabases && SecurityOptions.SystemDatabases.Contains(writableDb))
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    $"Writable database '{writableDb}' is blocked by allowSystemDatabases=false.");
            }

            var match = allowedDatabases.FirstOrDefault(
                allowed => allowed.Equals(writableDb, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    $"Writable database '{writableDb}' must also be listed in 'allowedDatabases'.");
            }
        }
    }

    public bool IsSchemaAllowed(string schema)
    {
        var normalized = SqlServerMcpOptions.NormalizeIdentifier(schema);
        var schemas = AllowedSchemas is { Length: > 0 } ? AllowedSchemas : ["dbo"];
        return schemas.Any(allowed => allowed.Equals(normalized, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class RuntimeOptions
{
    public string LogDirectory { get; init; } = "logs";

    public string CacheDirectory { get; init; } = "cache";

    public string TempDirectory { get; init; } = "tmp";

    public RuntimeOptions Resolve(string baseDirectory)
    {
        return new RuntimeOptions
        {
            LogDirectory = ResolvePath(baseDirectory, LogDirectory),
            CacheDirectory = ResolvePath(baseDirectory, CacheDirectory),
            TempDirectory = ResolvePath(baseDirectory, TempDirectory)
        };
    }

    private static string ResolvePath(string baseDirectory, string path)
    {
        return Path.IsPathFullyQualified(path)
            ? path
            : Path.GetFullPath(Path.Combine(baseDirectory, path));
    }
}

public sealed class ResponseOptions
{
    public const string ContentJson = "content_json";
    public const string StructuredOnly = "structured_only";
    public const string Dual = "dual";

    public string Format { get; set; } = ContentJson;

    public void Normalize()
    {
        Format = NormalizeFormat(Format);
    }

    internal static string NormalizeFormat(string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return ContentJson;
        }

        return format.Trim().ToLowerInvariant() switch
        {
            ContentJson => ContentJson,
            StructuredOnly => StructuredOnly,
            Dual => Dual,
            _ => throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                $"Unsupported response.format '{format}'.",
                $"Allowed values: {ContentJson}, {StructuredOnly}, {Dual}.")
        };
    }
}
