using System.Text.Json;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Sql;
using SqlServerMcp.Tools;

namespace SqlServerMcp.Infrastructure;

// Only the default backend can be bound to a deployment call. Each backend owns
// its own policies, credentials, connection strings and metadata snapshots.
internal sealed class SqlBackend
{
    public SqlServerMcpOptions Options { get; }
    public SqlConnectionFactory Connections { get; }
    public SqlMetadataService Metadata { get; }

    public SqlBackend(SqlServerMcpOptions options, IWindowsCredentialReader credentials)
    {
        Options = options;
        Connections = new SqlConnectionFactory(options, credentials);
        Metadata = new SqlMetadataService(options, Connections, new ReadonlySqlGuard(options));
    }
}

internal sealed class SqlServerRouter
{
    private readonly Dictionary<string, SqlBackend> _targets = new(StringComparer.OrdinalIgnoreCase);
    public SqlBackend Default { get; }
    public string Instructions { get; }

    public SqlServerRouter(SqlServerMcpOptions primary, IEnumerable<SqlServerMcpOptions> readOnly,
        IWindowsCredentialReader credentials)
    {
        if (primary.RoutePrefix is not null)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "routePrefix is only supported on --read-only-config.");
        }

        Default = new SqlBackend(primary, credentials);
        Register(Default);
        var secondary = new List<string>();
        foreach (var options in readOnly)
        {
            if (options.Deployment.AllowModuleDeployment || options.Deployment.AllowAdditiveTableDdl
                || options.Deployment.WritableDatabases.Length > 0)
            {
                throw new SqlMcpException(ErrorCodes.ConfigInvalid,
                    "A --read-only-config cannot enable deployment or specify writable databases.");
            }

            if (primary.Deployment.IsEnabled &&
                options.Server.Trim().Equals(primary.Server.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new SqlMcpException(ErrorCodes.ConfigInvalid,
                    "The deployment server cannot also be a read-only backend.");
            }

            if (options.RoutePrefix is { } prefix &&
                (prefix.Length is 0 or > 32 || !char.IsAsciiLetter(prefix[0]) ||
                    prefix.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_')))
            {
                throw new SqlMcpException(ErrorCodes.ConfigInvalid,
                    "routePrefix must start with a letter and use 1-32 ASCII letters, digits, '-' or '_'.");
            }

            Register(new SqlBackend(options, credentials));
            secondary.AddRange(options.GetEffectiveAllowedDatabases().Select(options.DatabaseRoute));
        }

        Instructions = McpHost.ServerInstructions;
        if (secondary.Count > 0)
        {
            Instructions += $" Default {primary.Database}. Explicit database required for read-only servers: {string.Join(", ", secondary)}."
                + " For cross-server compare_modules set database and otherDatabase.";
        }
    }

    private void Register(SqlBackend backend)
    {
        foreach (var db in backend.Options.GetEffectiveAllowedDatabases())
        {
            var route = backend.Options.DatabaseRoute(db);
            if (!_targets.TryAdd(route, backend))
            {
                throw new SqlMcpException(ErrorCodes.ConfigInvalid, $"Database route '{route}' occurs on multiple backends.");
            }
        }
    }

    public (SqlBackend Target, SqlBackend? Comparison) Resolve(string tool, IDictionary<string, JsonElement>? arguments)
    {
        var database = ReadDatabase(arguments, "database");
        if (tool == "deploy_tsql_script")
        {
            if (database is not null && Lookup(database) != Default)
            {
                throw new SqlMcpException(ErrorCodes.DeploymentNotAllowed,
                    "Deployment cannot target a read-only backend.");
            }

            Default.Options.ResolveWritableDatabase(database);
            return (Default, null);
        }

        var target = database is null ? Default : Lookup(database);
        var other = tool == "compare_modules" ? ReadDatabase(arguments, "otherDatabase") : null;
        return (target, other is null ? null : Lookup(other));
    }

    // Translate only after both endpoints have been resolved and deployment was checked.
    // Nested batch items and SQL identifiers remain local to the selected server.
    public static IDictionary<string, JsonElement> PhysicalArguments(IDictionary<string, JsonElement> arguments,
        SqlBackend target, SqlBackend? comparison)
    {
        if (target.Options.RoutePrefix is null && comparison?.Options.RoutePrefix is null)
        {
            return arguments;
        }

        var copy = new Dictionary<string, JsonElement>(arguments, StringComparer.Ordinal);
        Translate("database", target);
        Translate("otherDatabase", comparison);
        return copy;

        void Translate(string key, SqlBackend? backend)
        {
            if (backend?.Options.RoutePrefix is not null && ReadDatabase(arguments, key) is { } route)
            {
                var db = backend.Options.ResolveAllowedDatabase(backend.Options.UnwrapRoute(route));
                copy[key] = JsonSerializer.SerializeToElement(db);
            }
        }
    }

    // For rejected calls, show the requested server without binding or opening it.
    public SqlBackend ErrorContext(IDictionary<string, JsonElement>? arguments)
        => arguments is not null && arguments.TryGetValue("database", out var value)
            && value.ValueKind == JsonValueKind.String
            && _targets.TryGetValue(SqlServerMcpOptions.NormalizeIdentifier(value.GetString()!), out var target)
                ? target
                : Default;

    private SqlBackend Lookup(string database)
        => _targets.TryGetValue(SqlServerMcpOptions.NormalizeIdentifier(database), out var backend)
            ? backend
            : throw new SqlMcpException(ErrorCodes.ConfigInvalid, $"Database '{database}' is not in allowedDatabases.",
                hint: $"Allowed databases: {string.Join(", ", _targets.Keys)}.");

    private static string? ReadDatabase(IDictionary<string, JsonElement>? arguments, string key)
    {
        if (arguments is null || !arguments.TryGetValue(key, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, $"'{key}' must be a non-empty database name.");
        }

        return value.GetString();
    }
}

// Scoped by the MCP SDK. Fail closed if a call ever bypasses the routing filter.
internal sealed class SqlRequestRoute
{
    private SqlServerToolService? _service;
    public SqlServerToolService Service => _service ?? throw new InvalidOperationException("Missing SQL request route.");

    public void Bind(SqlBackend target, SqlBackend? comparison, ILogger logger)
    {
        if (_service is not null)
        {
            throw new InvalidOperationException("SQL request route is already bound.");
        }

        _service = new SqlServerToolService(target.Options, target.Connections, target.Metadata, logger)
        {
            ComparisonSource = comparison?.Metadata
        };
    }
}
