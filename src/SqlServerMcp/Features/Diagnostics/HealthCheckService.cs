using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Features.Diagnostics;

internal static class HealthCheckService
{
    private static readonly string? LoadedAssemblySha256 = ComputeLoadedAssemblySha256();

    private static int? IntValue(DbDataReader reader, string name) =>
        reader[name] is DBNull ? null : Convert.ToInt32(reader[name], CultureInfo.InvariantCulture);

    private static string? StringValue(DbDataReader reader, string name) =>
        reader[name] is DBNull ? null : Convert.ToString(reader[name], CultureInfo.CurrentCulture);

    internal static async Task<object> CheckAsync(CompiledTarget options, TextSearchOptions textSearch, ISingleRowQuery target,
        Func<bool, CancellationToken, Task<object>> validateSearch, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        object? connection = null;
        object? permissions = null;
        object? textSearchValidation = null;
        object? error = null;
        string? sqlServerProductVersion = null;
        string? sqlServerProductLevel = null;
        string? sqlServerEdition = null;

        try
        {
            const string sql = """
                               SELECT
                                   database_name=DB_NAME(),
                                   login_name=SUSER_SNAME(),
                                   user_name=USER_NAME(),
                                   server_name=@@SERVERNAME,
                                   sql_server_product_version=CONVERT(NVARCHAR(128), SERVERPROPERTY(N'ProductVersion')),
                                   sql_server_product_level=CONVERT(NVARCHAR(128), SERVERPROPERTY(N'ProductLevel')),
                                   sql_server_edition=CONVERT(NVARCHAR(256), SERVERPROPERTY(N'Edition')),
                                   has_select=HAS_PERMS_BY_NAME(DB_NAME(), N'DATABASE', N'SELECT'),
                                   has_view_definition=HAS_PERMS_BY_NAME(DB_NAME(), N'DATABASE', N'VIEW DEFINITION'),
                                   has_showplan=HAS_PERMS_BY_NAME(DB_NAME(), N'DATABASE', N'SHOWPLAN'),
                                   has_view_server_performance_state=HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER PERFORMANCE STATE'),
                                   has_view_server_state=HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER STATE'),
                                   is_db_datareader=IS_ROLEMEMBER(N'db_datareader'),
                                   is_db_datawriter=IS_ROLEMEMBER(N'db_datawriter');
                               """;

            var row = await target.ReadFirstAsync(sql,
                reader => new
                {
                    databaseName = reader.GetString(reader.GetOrdinal("database_name")),
                    loginName = reader.GetString(reader.GetOrdinal("login_name")),
                    userName = reader.GetString(reader.GetOrdinal("user_name")),
                    serverName = reader.GetString(reader.GetOrdinal("server_name")),
                    sqlServerProductVersion = StringValue(reader, "sql_server_product_version"),
                    sqlServerProductLevel = StringValue(reader, "sql_server_product_level"),
                    sqlServerEdition = StringValue(reader, "sql_server_edition"),
                    hasSelect = IntValue(reader, "has_select") == 1,
                    hasViewDefinition = IntValue(reader, "has_view_definition") == 1,
                    hasShowplan = IntValue(reader, "has_showplan") == 1,
                    hasViewServerPerformanceState = ReadNullablePermission(IntValue(reader, "has_view_server_performance_state")),
                    hasViewServerState = ReadNullablePermission(IntValue(reader, "has_view_server_state")),
                    isDbDatareader = IntValue(reader, "is_db_datareader") == 1,
                    isDbDatawriter = IntValue(reader, "is_db_datawriter") == 1
                },
                cancellationToken) ?? throw new InvalidOperationException("Sequence contains no elements");
            sqlServerProductVersion = row.sqlServerProductVersion;
            sqlServerProductLevel = row.sqlServerProductLevel;
            sqlServerEdition = row.sqlServerEdition;
            connection = new
            {
                ok = true,
                row.databaseName,
                row.loginName,
                row.userName,
                row.serverName,
                row.sqlServerProductVersion,
                row.sqlServerProductLevel,
                row.sqlServerEdition
            };
            var serverLevelDmvAccess = BuildServerLevelDmvAccess(
                row.sqlServerProductVersion,
                row.hasViewServerPerformanceState,
                row.hasViewServerState,
                options.Policy.AllowDmvQueries,
                options.Policy.AllowServerLevelDmv);
            var permissionGuidance = BuildHealthPermissionGuidance(
                row.databaseName,
                row.loginName,
                row.userName,
                row.hasViewDefinition,
                row.hasShowplan,
                serverLevelDmvAccess);
            permissions = new
            {
                row.hasSelect,
                row.hasViewDefinition,
                row.hasShowplan,
                row.isDbDatareader,
                row.isDbDatawriter,
                sqlServerEffectivePermissions = serverLevelDmvAccess.SqlServer,
                mcpPolicy = serverLevelDmvAccess.McpPolicy,
                serverLevelDmvAccess,
                recommendations = permissionGuidance.Recommendations
                    .Concat(serverLevelDmvAccess.Recommendations)
                    .ToArray(),
                permissionGuidance
            };

            try
            {
                textSearchValidation = await validateSearch(row.hasViewDefinition, cancellationToken);
            }
            catch (SqlMcpException ex)
            {
                textSearchValidation = new
                {
                    ok = false,
                    errorCode = ex.ErrorCode,
                    message = ex.Message,
                    detail = ex.Detail
                };
            }
        }
        catch (SqlMcpException ex)
        {
            connection = new { ok = false };
            error = new
            {
                errorCode = ex.ErrorCode,
                sqlErrorNumber = ex.SqlErrorNumber,
                errorDetails = ex.ErrorDetails as SqlConnectionFailure,
                message = ex.Message,
                detail = ex.Detail,
                hint = ex.Hint ?? Core.SqlErrorCatalog.BuildSqlErrorHint(ex.ErrorCode)
            };
        }
        catch (Exception ex)
        {
            connection = new { ok = false };
            error = new
            {
                errorCode = ErrorCodes.UnknownError,
                message = ex.Message
            };
        }

        stopwatch.Stop();
        var mcpServerVersion = GetServerVersion();
        return new
        {
            ok = error is null,
            mcpServerVersion,
            mcpInformationalVersion = GetInformationalVersion(),
            mcpAssemblySha256 = GetLoadedAssemblySha256(),
            serverVersion = mcpServerVersion,
            serverVersionSemantics = "compatibility_alias_of_mcpServerVersion",
            sqlServerProductVersion,
            sqlServerProductLevel,
            sqlServerEdition,
            config = new
            {
                configPath = options.ConfigPath,
                server = options.Server,
                database = options.Database,
                connection = options.ConnectionName,
                profile = options.Policy.ProfileId,
                operations = DatabasePolicy.Names.Where(item => options.Policy.Has(item.Value))
                    .Select(item => item.Key).ToArray(),
                indirectWriteRisk = options.Policy.IndirectWriteRisk,
                runtime = new
                {
                    logDirectory = options.Runtime.LogDirectory,
                    cacheDirectory = options.Runtime.CacheDirectory,
                    tempDirectory = options.Runtime.TempDirectory,
                    logDirectoryExists = Directory.Exists(options.Runtime.LogDirectory),
                    cacheDirectoryExists = Directory.Exists(options.Runtime.CacheDirectory),
                    tempDirectoryExists = Directory.Exists(options.Runtime.TempDirectory)
                }
            },
            limits = options.Limits,
            security = new
            {
                options.Policy.AllowDmvQueries,
                options.Policy.AllowServerLevelDmv,
                options.Policy.AllowCrossDatabase,
                allowSystemDatabases = false
            },
            deployment = new
            {
                operations = DatabasePolicy.Names.Where(item => (item.Value & DatabasePolicy.DeploymentMask) != 0
                    && options.Policy.Has(item.Value)).Select(item => item.Key).ToArray(),
                writableDatabases = options.Policy.HasAnyDeployment ? new[] { options.Database } : [],
                allowedSchemas = options.Policy.AllowedSchemas.Length == 0 ? ["dbo"] :
                    options.Policy.AllowedSchemas.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                isCurrentDatabaseWritable = options.Policy.HasAnyDeployment,
                backupDirectory = options.Policy.HasAnyDeployment ? options.BackupDirectory : null
            },
            textSearch = new
            {
                snippetLength = textSearch.SnippetLength,
                targetCount = textSearch.Targets.Length,
                enabledTargetCount = textSearch.Targets.Count(target => target.Enabled),
                profiles = textSearch.Targets
                    .Where(target => target.Enabled)
                    .Select(target => target.Profile)
                    .Where(profile => !string.IsNullOrWhiteSpace(profile))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(profile => profile)
                    .ToArray(),
                validation = textSearchValidation
            },
            connection,
            permissions,
            error,
            elapsedMs = stopwatch.ElapsedMilliseconds
        };
    }

    internal static ServerLevelDmvAccess BuildServerLevelDmvAccess(
        string? sqlServerProductVersion,
        bool? hasViewServerPerformanceState,
        bool? hasViewServerState,
        bool allowDmvQueries,
        bool allowServerLevelDmv)
    {
        var majorVersion = int.TryParse(
            sqlServerProductVersion?.Split('.', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var parsedMajorVersion)
            ? parsedMajorVersion
            : (int?)null;
        var requiredPermission = majorVersion is >= 16
            ? "VIEW SERVER PERFORMANCE STATE"
            : "VIEW SERVER STATE";
        var hasRequiredPermission = majorVersion is >= 16
            ? hasViewServerPerformanceState
            : hasViewServerState;
        var policyAllowed = allowDmvQueries && allowServerLevelDmv;
        var blockedBy = new List<string>();
        var recommendations = new List<string>();

        if (hasRequiredPermission is not true)
        {
            blockedBy.Add(hasRequiredPermission is null
                ? "SQL_SERVER_PERMISSION_UNKNOWN"
                : "SQL_SERVER_PERMISSION");
            recommendations.Add(
                hasRequiredPermission is null
                    ? $"SQL Server effective permission could not be determined: {requiredPermission}. Verify it before relying on server-level DMV access."
                    : $"SQL Server permission missing: {requiredPermission}. Wrapper views over server-level DMVs can fail with SQL error 300 even when ordinary SELECT succeeds.");
        }

        if (!policyAllowed)
        {
            blockedBy.Add("MCP_POLICY");
            recommendations.Add(
                !allowDmvQueries
                    ? "MCP policy blocks DMV access: security.allowDmvQueries=false."
                    : "MCP policy blocks direct server-level DMV access: security.allowServerLevelDmv=false.");
        }

        return new ServerLevelDmvAccess(
            new ServerLevelDmvSqlPermissions(
                requiredPermission,
                hasRequiredPermission,
                hasViewServerPerformanceState,
                hasViewServerState),
            new ServerLevelDmvMcpPolicy(
                allowDmvQueries,
                allowServerLevelDmv,
                policyAllowed),
            hasRequiredPermission is true && policyAllowed,
            blockedBy.ToArray(),
            recommendations.ToArray(),
            "MCP policy and SQL Server permissions are independent. A wrapper view can pass MCP text guards but still be rejected by SQL Server for an underlying server-level DMV.");
    }

    private static bool? ReadNullablePermission(int? value) => value switch
    {
        1 => true,
        0 => false,
        _ => null
    };

    internal static string QuoteSqlIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("SQL identifier is required.", nameof(identifier));
        }

        return $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";
    }

    internal static HealthPermissionGuidance BuildHealthPermissionGuidance(
        string databaseName,
        string loginName,
        string userName,
        bool hasViewDefinition,
        bool hasShowplan,
        ServerLevelDmvAccess serverLevelDmvAccess)
    {
        var recommendations = new List<string>();
        var adminSql = new List<HealthAdminSqlSuggestion>();
        var quotedDatabase = QuoteSqlIdentifier(databaseName);
        var quotedUser = QuoteSqlIdentifier(userName);
        var quotedLogin = QuoteSqlIdentifier(loginName);

        if (!hasViewDefinition)
        {
            recommendations.Add(
                $"Database user '{userName}' is missing VIEW DEFINITION in database '{databaseName}'. Ask an authorized database administrator to review the suggested admin SQL.");
            adminSql.Add(new HealthAdminSqlSuggestion(
                "database",
                "database_user",
                userName,
                "VIEW DEFINITION",
                "Suggested database-level grant for an authorized administrator to review.",
                $"USE {quotedDatabase}; GRANT VIEW DEFINITION TO {quotedUser};",
                SuggestionOnly: true));
        }

        if (!hasShowplan)
        {
            recommendations.Add(
                $"Database user '{userName}' is missing SHOWPLAN in database '{databaseName}'. Ask an authorized database administrator to review the suggested admin SQL.");
            adminSql.Add(new HealthAdminSqlSuggestion(
                "database",
                "database_user",
                userName,
                "SHOWPLAN",
                "Suggested database-level grant for an authorized administrator to review.",
                $"USE {quotedDatabase}; GRANT SHOWPLAN TO {quotedUser};",
                SuggestionOnly: true));
        }

        if (serverLevelDmvAccess.SqlServer.HasRequiredPermission is false)
        {
            var requiredPermission = serverLevelDmvAccess.SqlServer.RequiredPermission;
            adminSql.Add(new HealthAdminSqlSuggestion(
                "server",
                "login",
                loginName,
                requiredPermission,
                "Suggested server-level grant for an authorized administrator to review.",
                $"GRANT {requiredPermission} TO {quotedLogin};",
                SuggestionOnly: true));
        }

        return new HealthPermissionGuidance(
            recommendations.ToArray(),
            adminSql.ToArray(),
            "The SQL statements are suggestions for an authorized administrator. health_check is read-only and never executes them.",
            AutomaticallyExecuted: false);
    }

    internal static string GetServerVersion()
    {
        return typeof(HealthCheckService).Assembly.GetName().Version?.ToString()
            ?? typeof(HealthCheckService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? "unknown";
    }

    internal static string GetInformationalVersion()
    {
        return typeof(HealthCheckService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? GetServerVersion();
    }

    internal static string? GetLoadedAssemblySha256() => LoadedAssemblySha256;

    private static string? ComputeLoadedAssemblySha256()
    {
        try
        {
            var location = typeof(HealthCheckService).Assembly.Location;
            if (string.IsNullOrWhiteSpace(location) || !File.Exists(location))
            {
                return null;
            }

            using var stream = new FileStream(location, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    internal sealed record ServerLevelDmvAccess(
        ServerLevelDmvSqlPermissions SqlServer,
        ServerLevelDmvMcpPolicy McpPolicy,
        bool EffectiveAccess,
        string[] BlockedBy,
        string[] Recommendations,
        string FinalDecisionExplanation);

    internal sealed record ServerLevelDmvSqlPermissions(
        string RequiredPermission,
        bool? HasRequiredPermission,
        bool? HasViewServerPerformanceState,
        bool? HasViewServerState);

    internal sealed record ServerLevelDmvMcpPolicy(
        bool AllowDmvQueries,
        bool AllowServerLevelDmv,
        bool Allowed);

    internal sealed record HealthPermissionGuidance(
        string[] Recommendations,
        HealthAdminSqlSuggestion[] AdminSql,
        string Notice,
        bool AutomaticallyExecuted);

    internal sealed record HealthAdminSqlSuggestion(
        string Scope,
        string PrincipalType,
        string Principal,
        string RequiredPermission,
        string Description,
        string Sql,
        bool SuggestionOnly);
}
