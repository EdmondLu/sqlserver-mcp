using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Tools;

namespace SqlServerMcp.Sql;

public sealed partial class SqlMetadataService
{
    private const int DefaultModuleContextLines = 3;
    private const int MaxModuleContextLines = 50;
    private const long MaxCompareFileBytes = 10 * 1024 * 1024;
    private const int DefaultRepoCompareCandidateLimit = 10;
    private const int MaxRepoCompareCandidateLimit = 50;
    private const int MaxRepoCompareFilesScanned = 20_000;
    private const int MaxDiffSyncLookahead = 200;
    private const int DefaultCompactDiffHunks = 8;
    private const int DefaultCompactDiffLinesPerSide = 120;
    private const int MaxConfiguredDiffHunks = 50;
    private const int MaxConfiguredDiffLinesPerSide = 1000;
    internal const int InlineTableColumnLimit = 60;
    internal const int InlineTotalColumnLimit = 120;
    internal const double ReferencedColumnCandidateThreshold = 0.52;
    internal const double HighSimilarityColumnThreshold = 0.65;
    internal const double UnscopedColumnCandidateThreshold = 0.45;
    private const int MaxReferencedObjectsForErrorSuggestions = 16;
    private const int MaxInvalidColumnsForErrorSuggestions = 10;
    private static readonly TimeSpan ModuleCatalogFreshness = TimeSpan.FromSeconds(10);
    private static readonly Regex Sql207InvalidColumnRegex = new(
        @"(?:Invalid column name\s+'(?<value>[^']+)'|列名\s*'(?<value>[^']+)'\s*无效)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex QuotedReferenceRegex = new(
        @"'(?<value>[^']+)'",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex FallbackReferencedTableRegex = new(
        @"\b(?:FROM|JOIN)\s+(?<target>(?:\[(?:[^\]\r\n]|\]\])+\]|[\p{L}_][\p{L}\p{N}_$#@]*)(?:\s*\.\s*(?:\[(?:[^\]\r\n]|\]\])+\]|[\p{L}_][\p{L}\p{N}_$#@]*)?)*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex TempTableNameRegex = new(@"(?<![#\w])#[A-Za-z_][A-Za-z0-9_]*", RegexOptions.Compiled);
    private static readonly Regex SqlBatchSeparatorRegex = new(@"^\s*GO(?:\s+\d+)?\s*;?\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SqlModuleCreateRegex = new(
        @"^\s*(?:CREATE\s+OR\s+ALTER|CREATE|ALTER)\s+(PROC(?:EDURE)?|FUNCTION|VIEW|TRIGGER)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SqlSessionSetRegex = new(
        @"^\s*SET\s+(?:ANSI_NULLS|QUOTED_IDENTIFIER|NOCOUNT)\s+(?:ON|OFF)\s*;?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SqlIdentifierCandidateRegex = new(
        @"\[[^\]\r\n]+\]|[@#]?[\p{L}_][\p{L}\p{N}_$#@]*",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly HashSet<string> SqlIdentifierKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ADD", "ALL", "ALTER", "AND", "AS", "ASC", "BEGIN", "BY", "CASE", "CATCH", "COMMIT", "CREATE",
        "CROSS", "DECLARE", "DELETE", "DESC", "DISTINCT", "DROP", "ELSE", "END", "EXEC", "EXECUTE", "EXISTS",
        "FROM", "FULL", "FUNCTION", "GROUP", "HAVING", "IF", "IN", "INNER", "INSERT", "INTO", "IS", "JOIN",
        "LEFT", "MERGE", "NOT", "NULL", "ON", "OR", "ORDER", "OUTER", "PROCEDURE", "RETURN", "RIGHT", "ROLLBACK",
        "SELECT", "SET", "TABLE", "THEN", "THROW", "TOP", "TRAN", "TRANSACTION", "TRIGGER", "TRUNCATE", "TRY",
        "UNION", "UPDATE", "VALUES", "VIEW", "WHEN", "WHERE", "WITH"
    };
    private static readonly string[] DefaultRepoComparePatterns = ["**/*.sql"];
    private static readonly string[] ModuleSearchNextActions =
    [
        "Use get_module_definition with keywords or startLine/endLine and includeLineNumbers=true.",
        "Use compare_local_to_db with filePath to compare a known local SQL file.",
        "Use compare_local_to_db to auto-discover a matching repository .sql file and compare it with the database module."
    ];
    private static readonly string[] ModuleDefinitionNextActions =
    [
        "compare_local_to_db checks equivalence, not deployment history. Supply filePath or let it find the repository file."
    ];
    private static readonly string[] ModuleCompareNextActions =
    [
        "If the result differs, deploy the local SQL file to the target database or inspect the diff before changing the database.",
        "If the file path was guessed, use compare_local_to_db with a narrower root or patterns to confirm the intended source file."
    ];
    private static readonly HashSet<string> RepoCompareSkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".svn",
        ".hg",
        ".vs",
        "bin",
        "obj",
        "node_modules",
        "packages"
    };
    private static readonly string[] UsableColumnCandidates =
    [
        "usable",
        "is_usable",
        "enabled",
        "is_enabled",
        "enable",
        "is_enable",
        "active",
        "is_active"
    ];

    private static readonly string? LoadedAssemblySha256 = ComputeLoadedAssemblySha256();

    private readonly SqlServerMcpOptions _options;
    private readonly SqlConnectionFactory _connectionFactory;
    private readonly ReadonlySqlGuard _sqlGuard;
    private readonly DdlDeploymentSqlGuard _deploymentGuard;
    private readonly SemaphoreSlim _moduleCatalogRefreshLock = new(1, 1);
    private readonly SemaphoreSlim _dependencyEdgeRefreshLock = new(1, 1);
    private readonly ConcurrentDictionary<string, ModuleCatalogSnapshot> _moduleCatalogSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DependencyEdgeSnapshot> _dependencyEdgeSnapshots = new(StringComparer.OrdinalIgnoreCase);

    public SqlMetadataService(
        SqlServerMcpOptions options,
        SqlConnectionFactory connectionFactory,
        ReadonlySqlGuard sqlGuard,
        DdlDeploymentSqlGuard? deploymentGuard = null)
    {
        _ = LoadedAssemblySha256;
        _options = options;
        _connectionFactory = connectionFactory;
        _sqlGuard = sqlGuard;
        _deploymentGuard = deploymentGuard ?? new DdlDeploymentSqlGuard(options);
    }

    internal void ClearMetadataCaches()
    {
        _moduleCatalogSnapshots.Clear();
        _dependencyEdgeSnapshots.Clear();
    }

    internal void ClearDatabaseMetadataCaches(string database)
    {
        if (string.IsNullOrWhiteSpace(database))
        {
            return;
        }

        _moduleCatalogSnapshots.TryRemove(database, out _);
        _dependencyEdgeSnapshots.TryRemove(database, out _);
    }

    public async Task<object> TestConnectionAsync(CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               database_name=DB_NAME(),
                               login_name=SUSER_SNAME(),
                               user_name=USER_NAME(),
                               server_name=@@SERVERNAME;
                           """;

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(connection, sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new SqlMcpException(
                ErrorCodes.SqlConnectionFailed,
                "Connection test returned no rows.",
                hint: SqlConnectionFailure.Stop + "连接已建立，但测试查询未返回结果。请核对目标库和会话状态。");
        }

        return new
        {
            databaseName = reader.GetString(0),
            loginName = reader.GetString(1),
            userName = reader.GetString(2),
            serverName = reader.GetString(3)
        };
    }

    public async Task<object> HealthCheckAsync(CancellationToken cancellationToken)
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

            var rows = await QueryAsync(
                sql,
                [],
                reader => new
                {
                    databaseName = reader.GetString("database_name"),
                    loginName = reader.GetString("login_name"),
                    userName = reader.GetString("user_name"),
                    serverName = reader.GetString("server_name"),
                    sqlServerProductVersion = reader.GetNullableString("sql_server_product_version"),
                    sqlServerProductLevel = reader.GetNullableString("sql_server_product_level"),
                    sqlServerEdition = reader.GetNullableString("sql_server_edition"),
                    hasSelect = reader.GetNullableInt32("has_select") == 1,
                    hasViewDefinition = reader.GetNullableInt32("has_view_definition") == 1,
                    hasShowplan = reader.GetNullableInt32("has_showplan") == 1,
                    hasViewServerPerformanceState = ReadNullablePermission(reader.GetNullableInt32("has_view_server_performance_state")),
                    hasViewServerState = ReadNullablePermission(reader.GetNullableInt32("has_view_server_state")),
                    isDbDatareader = reader.GetNullableInt32("is_db_datareader") == 1,
                    isDbDatawriter = reader.GetNullableInt32("is_db_datawriter") == 1
                },
                cancellationToken);

            var row = rows.Single();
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
                _options.Security.AllowDmvQueries,
                _options.Security.AllowServerLevelDmv);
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
                textSearchValidation = await ValidateTextSearchTargetsAsync(row.hasViewDefinition, cancellationToken);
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
                hint = ex.Hint ?? SqlServerToolService.BuildSqlErrorHint(ex.ErrorCode)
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
                configPath = _options.ConfigPath,
                server = _options.Server,
                database = _connectionFactory.CurrentDatabase,
                connection = _options.ConnectionName,
                profile = _options.Policy?.ProfileId,
                operations = DatabasePolicy.Names.Where(item => _options.Policy?.Has(item.Value) == true)
                    .Select(item => item.Key).ToArray(),
                indirectWriteRisk = _options.Policy?.IndirectWriteRisk,
                runtime = new
                {
                    logDirectory = _options.Runtime.LogDirectory,
                    cacheDirectory = _options.Runtime.CacheDirectory,
                    tempDirectory = _options.Runtime.TempDirectory,
                    logDirectoryExists = Directory.Exists(_options.Runtime.LogDirectory),
                    cacheDirectoryExists = Directory.Exists(_options.Runtime.CacheDirectory),
                    tempDirectoryExists = Directory.Exists(_options.Runtime.TempDirectory)
                }
            },
            limits = _options.Limits,
            security = _options.Security,
            deployment = new
            {
                operations = DatabasePolicy.Names.Where(item => (item.Value & DatabasePolicy.DeploymentMask) != 0
                    && _options.Policy?.Has(item.Value) == true).Select(item => item.Key).ToArray(),
                writableDatabases = _options.Deployment.WritableDatabases,
                allowedSchemas = _options.Deployment.AllowedSchemas,
                isCurrentDatabaseWritable = _options.Deployment.IsEnabled
                    && _options.Deployment.WritableDatabases.Any(
                        db => db.Equals(_connectionFactory.CurrentDatabase, StringComparison.OrdinalIgnoreCase)),
                backupDirectory = _options.Deployment.IsEnabled ? _options.Deployment.ResolvedBackupDirectory : null
            },
            compare = new
            {
                repoExcludePatterns = _options.Compare.RepoExcludePatterns
            },
            textSearch = new
            {
                snippetLength = _options.TextSearch.SnippetLength,
                targetCount = _options.TextSearch.Targets.Length,
                enabledTargetCount = _options.TextSearch.Targets.Count(target => target.Enabled),
                profiles = _options.TextSearch.Targets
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
        return typeof(SqlMetadataService).Assembly.GetName().Version?.ToString()
            ?? typeof(SqlMetadataService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? "unknown";
    }

    internal static string GetInformationalVersion()
    {
        return typeof(SqlMetadataService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? GetServerVersion();
    }

    internal static string? GetLoadedAssemblySha256() => LoadedAssemblySha256;

    private static string? ComputeLoadedAssemblySha256()
    {
        try
        {
            var location = typeof(SqlMetadataService).Assembly.Location;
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

    private const int FindObjectsScanLimit = 20_000;

    internal sealed record FindObjectsQuery(
        string Sql, List<SqlParameter> Parameters, string? Keyword, string[]? ObjectTypes,
        string? ModifiedSince, string SortBy, string Fingerprint);

    internal static FindObjectsQuery BuildFindObjectsQuery(
        string? keyword, string[]? objectTypes, string? modifiedSince, string? sortBy)
    {
        keyword = string.IsNullOrWhiteSpace(keyword) ? null : keyword.Trim();
        modifiedSince = string.IsNullOrWhiteSpace(modifiedSince) ? null : modifiedSince.Trim();
        if (keyword is null && modifiedSince is null)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Either 'keyword' or 'modifiedSince' is required.");
        }

        sortBy = sortBy?.Trim().ToLowerInvariant() switch
        {
            null or "relevance" => keyword is null ? "modify_date" : "relevance",
            "modify_date" => "modify_date",
            "name" => "name",
            _ => throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Invalid sortBy.", sortBy,
                "Use relevance, modify_date, or name.")
        };
        var orderBy = sortBy switch
        {
            "modify_date" => "modify_date DESC, schema_name, object_name",
            "name" => "schema_name, object_name",
            _ => "matched_object_name DESC, matched_schema_name DESC, matched_description DESC, object_name, schema_name"
        };

        var objectTypeCodes = ObjectTypeMapper.MapObjectTypes(objectTypes);
        var fingerprint = ComputeSha256Hex(JsonSerializer.Serialize(new
        {
            tool = "find_objects",
            keyword,
            objectTypeCodes,
            modifiedSince,
            sortBy
        }));
        var parameters = new List<SqlParameter>();
        var typePredicates = BuildInPredicate("O.type", "type", objectTypeCodes, parameters);
        var dateFilter = string.Empty;
        if (modifiedSince is not null)
        {
            string[] formats = ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];
            if (!DateTimeOffset.TryParseExact(modifiedSince, formats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var since))
            {
                throw new SqlMcpException(ErrorCodes.ConfigInvalid, "modifiedSince must be an ISO 8601 date or timestamp.");
            }

            // sys.objects stores server-local time. Only convert inputs that specify an offset.
            if (modifiedSince.EndsWith('Z') || modifiedSince.AsSpan(10).ContainsAny('+', '-'))
            {
                parameters.Add(new("@modifiedSince", SqlDbType.DateTimeOffset) { Value = since });
                dateFilter = "AND O.modify_date >= CONVERT(datetime2, SWITCHOFFSET(@modifiedSince, DATEPART(TZOFFSET, SYSDATETIMEOFFSET())))";
            }
            else
            {
                parameters.Add(new("@modifiedSince", SqlDbType.DateTime2) { Value = since.DateTime });
                dateFilter = "AND O.modify_date >= @modifiedSince";
            }
        }

        var terms = SplitKeyword(keyword ?? string.Empty);
        for (var i = 0; i < terms.Count; i++)
        {
            parameters.Add(new($"@term{i}", SqlDbType.NVarChar, 4000) { Value = $"%{terms[i]}%" });
        }

        string Match(string expression) => terms.Count == 0 ? "1=0" : BuildLikeAny(expression, terms.Count);
        var matches = terms.Count == 0 ? "1=1"
            : "matched_object_name=1 OR matched_schema_name=1 OR matched_description=1 OR column_name IS NOT NULL";

        // Rank objects, not joined column rows. Only matching columns need to travel with each object.
        var sql = $"""
                   WITH candidates AS (
                       SELECT O.object_id, schema_name=S.name, object_name=O.name,
                           object_type=O.type, object_type_desc=O.type_desc,
                           parent_object=CASE WHEN O.type=N'TR' THEN OBJECT_NAME(O.parent_object_id) END,
                           O.create_date, O.modify_date,
                           description=CONVERT(NVARCHAR(4000), OEP.value),
                           matched_object_name=CASE WHEN ({Match("O.name")}) THEN 1 ELSE 0 END,
                           matched_schema_name=CASE WHEN ({Match("S.name")}) THEN 1 ELSE 0 END,
                           matched_description=CASE WHEN ({Match("CONVERT(NVARCHAR(4000), OEP.value)")}) THEN 1 ELSE 0 END,
                           M.column_id, M.column_name,
                           matched_column_name=ISNULL(M.matched_column_name, 0),
                           matched_column_description=ISNULL(M.matched_column_description, 0)
                       FROM sys.objects O
                       INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                       LEFT JOIN sys.extended_properties OEP ON OEP.class=1
                           AND OEP.major_id=O.object_id AND OEP.minor_id=0 AND OEP.name=N'MS_Description'
                       OUTER APPLY (
                           SELECT C.column_id, column_name=C.name,
                               matched_column_name=CASE WHEN ({Match("C.name")}) THEN 1 ELSE 0 END,
                               matched_column_description=CASE WHEN ({Match("CONVERT(NVARCHAR(4000), CEP.value)")}) THEN 1 ELSE 0 END
                           FROM sys.columns C
                           LEFT JOIN sys.extended_properties CEP ON CEP.class=1
                               AND CEP.major_id=C.object_id AND CEP.minor_id=C.column_id AND CEP.name=N'MS_Description'
                           WHERE C.object_id=O.object_id
                               AND ({Match("C.name")} OR {Match("CONVERT(NVARCHAR(4000), CEP.value)")})
                       ) M
                       WHERE O.is_ms_shipped=0 AND {typePredicates} {dateFilter}
                   ), ranked AS (
                       SELECT *, object_rank=DENSE_RANK() OVER (ORDER BY {orderBy}, object_id)
                       FROM candidates WHERE {matches}
                   )
                   SELECT TOP ({FindObjectsScanLimit + 1}) * FROM ranked
                   WHERE object_rank > @offset AND object_rank <= @lastRank
                   ORDER BY object_rank, column_id;
                   """;
        return new(sql, parameters, keyword, objectTypes, modifiedSince, sortBy, fingerprint);
    }

    public async Task<object> FindObjectsAsync(
        string? keyword = null,
        string[]? objectTypes = null,
        int? limit = null,
        string? cursor = null,
        CancellationToken cancellationToken = default,
        string? modifiedSince = null,
        string? sortBy = null)
    {
        var query = BuildFindObjectsQuery(keyword, objectTypes, modifiedSince, sortBy);
        var effectiveLimit = _options.Limits.ClampRows(limit);
        var offset = DecodeCursor(cursor, query.Fingerprint);
        query.Parameters.Add(new("@offset", SqlDbType.Int) { Value = offset });
        query.Parameters.Add(new("@lastRank", SqlDbType.BigInt) { Value = (long)offset + effectiveLimit + 1 });

        var rows = await QueryAsync(query.Sql, query.Parameters, reader => new ObjectMatchRow(
            reader.GetInt32("object_id"),
            reader.GetString("schema_name"),
            reader.GetString("object_name"),
            reader.GetString("object_type"),
            reader.GetString("object_type_desc"),
            reader.GetNullableString("description"),
            reader.GetNullableString("parent_object"),
            reader.GetDateTime("create_date"),
            reader.GetDateTime("modify_date"),
            reader.GetNullableString("column_name"),
            reader.GetBooleanFromInt("matched_object_name"),
            reader.GetBooleanFromInt("matched_schema_name"),
            reader.GetBooleanFromInt("matched_description"),
            reader.GetBooleanFromInt("matched_column_name"),
            reader.GetBooleanFromInt("matched_column_description")),
            cancellationToken);

        return BuildFindObjectsPage(rows, query, effectiveLimit, cursor, offset);
    }

    internal object BuildFindObjectsPage(
        IReadOnlyList<ObjectMatchRow> rows, FindObjectsQuery query, int effectiveLimit, string? cursor, int offset)
    {
        var scanTruncated = rows.Count > FindObjectsScanLimit;
        var groupedItems = rows.Take(FindObjectsScanLimit)
            .GroupBy(row => row.ObjectId)
            .Select(group =>
            {
                var first = group.First();
                var matchedBy = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                var matchedColumns = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var row in group)
                {
                    if (row.MatchedObjectName) matchedBy.Add("object_name");
                    if (row.MatchedSchemaName) matchedBy.Add("schema_name");
                    if (row.MatchedDescription) matchedBy.Add("description");
                    if (row.MatchedColumnName) matchedBy.Add("column_name");
                    if (row.MatchedColumnDescription) matchedBy.Add("column_description");
                    if ((row.MatchedColumnName || row.MatchedColumnDescription) && !string.IsNullOrWhiteSpace(row.ColumnName))
                    {
                        matchedColumns.Add(row.ColumnName);
                    }
                }

                return new
                {
                    schema = first.SchemaName,
                    name = first.ObjectName,
                    type = ObjectTypeMapper.ToPublicType(first.ObjectType),
                    typeDesc = first.ObjectTypeDesc,
                    description = first.Description,
                    parentObject = first.ParentObject,
                    createDate = first.CreateDate,
                    modifyDate = first.ModifyDate,
                    matchedBy = matchedBy.ToArray(),
                    matchedColumns = matchedColumns.ToArray()
                };
            })
            .ToArray();

        // Defer a potentially incomplete group, except when one very wide object fills the entire scan.
        var completeGroups = scanTruncated ? Math.Max(1, groupedItems.Length - 1) : groupedItems.Length;
        var items = groupedItems.Take(Math.Min(effectiveLimit, completeGroups)).ToArray();
        var nextOffset = offset + items.Length;
        var hasMore = scanTruncated || items.Length < groupedItems.Length;
        var nextCursor = hasMore ? EncodeCursor(nextOffset, query.Fingerprint) : null;

        var hint = scanTruncated && groupedItems.Length == 1
            ? "Column matches exceeded the scan limit. Narrow keyword or use nextRequest.cursor for subsequent objects."
            : hasMore ? "Use nextRequest.cursor for the next page, or narrow keyword/objectTypes." : null;

        return new
        {
            items,
            count = items.Length,
            limit = effectiveLimit,
            cursor,
            nextCursor,
            hasMore,
            scanTruncated,
            truncated = hasMore,
            resultInfo = BuildResultInfo(items.Length, effectiveLimit, hasMore, hint, hasMore ? "page" : null),
            nextRequest = hasMore
                ? new { connection = _options.ConnectionName, database = _connectionFactory.CurrentDatabase,
                    query.Keyword, query.ObjectTypes, query.ModifiedSince, query.SortBy, limit = effectiveLimit, cursor = nextCursor }
                : null,
            hint
        };
    }

    public async Task<object> ResolveObjectAsync(
        string name,
        string? schema,
        string[]? objectTypes,
        int? limit,
        CancellationToken cancellationToken)
    {
        var (resolvedDatabase, requestedSchema, requestedName) = _options.ResolveQualifiedObject(
            null,
            schema,
            name,
            "dbo",
            _connectionFactory.CurrentDatabase);
        if (!IsSafeIdentifier(requestedSchema) || !IsSafeIdentifier(requestedName))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Object reference contains an invalid identifier.",
                name);
        }

        using var _ = _connectionFactory.UseDatabase(resolvedDatabase);
        var effectiveLimit = Math.Clamp(limit ?? 10, 1, 50);
        var typeCodes = ObjectTypeMapper.MapAllTypes(objectTypes);
        var parameters = new List<SqlParameter>();
        var typePredicate = BuildInPredicate("O.type", "resolveType", typeCodes, parameters);
        const int scanLimit = 20_000;
        parameters.Add(new("@scanLimit", SqlDbType.Int) { Value = scanLimit });

        var sql = $"""
                   SELECT TOP (@scanLimit)
                       object_id=O.object_id,
                       schema_name=S.name,
                       object_name=O.name,
                       object_type=O.type,
                       object_type_desc=O.type_desc,
                       create_date=O.create_date,
                       modify_date=O.modify_date,
                       description=CONVERT(NVARCHAR(4000), EP.value)
                   FROM sys.objects O
                   INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                   LEFT JOIN sys.extended_properties EP ON EP.class=1
                       AND EP.major_id=O.object_id
                       AND EP.minor_id=0
                       AND EP.name=N'MS_Description'
                   WHERE O.is_ms_shipped=0
                       AND {typePredicate}
                   ORDER BY S.name, O.type, O.name;
                   """;

        var rows = await QueryAsync(
            sql,
            parameters,
            reader => new DbObjectInfo(
                reader.GetInt32("object_id"),
                reader.GetString("schema_name"),
                reader.GetString("object_name"),
                reader.GetString("object_type").Trim(),
                reader.GetString("object_type_desc"),
                reader.GetDateTime("create_date"),
                reader.GetDateTime("modify_date"),
                reader.GetNullableString("description")),
            cancellationToken);

        var candidates = rows
            .Select(row => BuildObjectResolutionCandidate(row, requestedSchema, requestedName))
            .Where(candidate => candidate.Score >= 150)
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.Type, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase)
            .Take(effectiveLimit)
            .ToArray();
        var exact = candidates.FirstOrDefault(candidate =>
            candidate.Name.Equals(requestedName, StringComparison.OrdinalIgnoreCase)
            && candidate.Schema.Equals(requestedSchema, StringComparison.OrdinalIgnoreCase));

        return new
        {
            input = new
            {
                original = name,
                schema = requestedSchema,
                name = requestedName
            },
            exists = exact is not null,
            resolved = exact,
            candidates,
            candidateCount = candidates.Length,
            scannedObjectCount = rows.Count,
            scanTruncated = rows.Count >= scanLimit,
            hint = exact is null
                ? "Use a high-ranked candidate, then inspect it with get_object_overview or describe_table."
                : null
        };
    }

    public async Task<IReadOnlyList<string>> GetSqlErrorSuggestionsAsync(
        int sqlErrorNumber,
        string message,
        string? sql,
        CancellationToken cancellationToken,
        int? lineNumber = null)
    {
        if (sqlErrorNumber == 208)
        {
            if (_options.Policy?.Has(SqlPermission.ViewDefinition) == false) return [];
            var quotedReference = QuotedReferenceRegex.Match(message);
            if (!quotedReference.Success)
            {
                return [];
            }

            var resolved = await ResolveObjectAsync(quotedReference.Groups["value"].Value, null, null, 5, cancellationToken);
            var element = JsonSerializer.SerializeToElement(resolved, JsonResponse.Options);
            return element.GetProperty("candidates")
                .EnumerateArray()
                .Select(candidate => $"{candidate.GetProperty("schema").GetString()}.{candidate.GetProperty("name").GetString()}")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        if (sqlErrorNumber != 207)
        {
            return [];
        }

        var invalidColumns = ExtractInvalidColumnNames(message);
        if (invalidColumns.Length == 0)
        {
            return [];
        }

        var currentDatabase = _connectionFactory.CurrentDatabase;
        var suggestions = await GetReferencedColumnSuggestionsAsync(invalidColumns, sql, lineNumber, currentDatabase,
            _options, async batch =>
            {
                var (scopedSql, scopedParameters) = BuildReferencedObjectColumnsQuery(batch.Objects);
                using var _ = _connectionFactory.UseDatabase(batch.Database);
                return await QueryAsync(
                    scopedSql,
                    scopedParameters,
                    reader => (
                        Database: (string?)batch.Database,
                        Schema: reader.GetString("schema_name"),
                        ObjectName: reader.GetString("object_name"),
                        ColumnName: reader.GetString("column_name")),
                    cancellationToken);
            }, cancellationToken);
        if (suggestions is not null)
        {
            return suggestions;
        }

        var unscopedParameters = new List<SqlParameter>(invalidColumns.Length);
        var matchPredicates = new List<string>(invalidColumns.Length);
        for (var i = 0; i < invalidColumns.Length; i++)
        {
            var paramName = $"@requested{i}";
            var value = invalidColumns[i];
            unscopedParameters.Add(new SqlParameter(paramName, SqlDbType.NVarChar, 128)
            {
                Value = value.Length <= 128 ? value : value[..128]
            });
            matchPredicates.Add($"CHARINDEX({paramName}, C.name) > 0 OR CHARINDEX(C.name, {paramName}) > 0");
        }

        var columnSql = $"""
                         SELECT TOP (5000)
                             schema_name=S.name,
                             object_name=O.name,
                             column_name=C.name
                         FROM sys.columns C
                         INNER JOIN sys.objects O ON O.object_id=C.object_id
                         INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                         WHERE O.is_ms_shipped=0 AND O.type IN (N'U', N'V')
                         ORDER BY
                             CASE WHEN {string.Join(" OR ", matchPredicates)} THEN 0 ELSE 1 END,
                             ABS(LEN(C.name) - LEN(@requested0)),
                             S.name, O.name, C.column_id;
                         """;
        var rows = await QueryAsync(
            columnSql,
            unscopedParameters,
            reader => (
                Database: (string?)currentDatabase,
                Schema: reader.GetString("schema_name"),
                ObjectName: reader.GetString("object_name"),
                ColumnName: reader.GetString("column_name")),
            cancellationToken);
        return RankColumnSuggestions(invalidColumns, rows, currentDatabase: currentDatabase);
    }

    internal static async Task<string[]?> GetReferencedColumnSuggestionsAsync(
        IReadOnlyList<string> invalidColumns, string? sql, int? lineNumber, string currentDatabase,
        SqlServerMcpOptions options,
        Func<ReferencedDatabaseBatch, Task<List<(string? Database, string Schema, string ObjectName, string ColumnName)>>> lookup,
        CancellationToken cancellationToken)
    {
        // Null requests an unscoped retry. An empty result suppresses both lookup paths.
        if (options.Policy?.Has(SqlPermission.ViewDefinition) == false) return [];
        var references = ExtractReferencedObjectNames(sql, lineNumber, out var lineScoped);
        while (true)
        {
            var scope = ResolveReferencedObjectScope(references, currentDatabase, options);
            var rows = new List<(string? Database, string Schema, string ObjectName, string ColumnName)>();
            foreach (var batch in scope.AllowedBatches)
            {
                try
                {
                    rows.AddRange(await lookup(batch));
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested && (lineScoped || scope.AllowedBatches.Count > 1))
                {
                    // Try other accessible databases or the full script if the statement lookup failed.
                }
            }

            if (!lineScoped || rows.Count > 0)
            {
                // Only a script without any references should use the existing unscoped column search.
                return references.Count == 0 ? null : RankColumnSuggestions(
                    invalidColumns, rows, scope.AllowedReferences, currentDatabase, scope.SkippedNotes);
            }

            references = ExtractReferencedObjectNames(sql);
            lineScoped = false;
        }
    }

    internal static string[] ExtractInvalidColumnNames(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return [];
        }

        var matches = Sql207InvalidColumnRegex.Matches(message);
        if (matches.Count == 0)
        {
            matches = QuotedReferenceRegex.Matches(message);
        }

        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in matches)
        {
            var value = match.Groups["value"].Value.Trim();
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
            {
                results.Add(value);
                if (results.Count >= MaxInvalidColumnsForErrorSuggestions)
                {
                    break;
                }
            }
        }

        return results.ToArray();
    }

    internal static IReadOnlyList<(string? Database, string? Schema, string Name)> ExtractReferencedObjectNames(
        string? sql, int? lineNumber = null)
        => ExtractReferencedObjectNames(sql, lineNumber, out _);

    private static IReadOnlyList<(string? Database, string? Schema, string Name)> ExtractReferencedObjectNames(
        string? sql, int? lineNumber, out bool lineScoped)
    {
        lineScoped = false;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return [];
        }

        var results = new List<(string? Database, string? Schema, string Name)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cteNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var parser = new TSql180Parser(initialQuotedIdentifiers: true);
            using var reader = new StringReader(sql);
            var fragment = parser.Parse(reader, out _);
            if (lineNumber is > 0 && fragment is TSqlScript script)
            {
                var finder = new StatementAtLineVisitor(lineNumber.Value);
                script.Accept(finder);
                if (finder.Target is not null && finder.StatementCount > 1)
                {
                    fragment = finder.Target;
                    lineScoped = true;
                }
            }
            if (fragment is not null)
            {
                fragment.Accept(new ReferencedObjectCollector(results, seen, cteNames));
                results.RemoveAll(r => r.Database is null && r.Schema is null && cteNames.Contains(r.Name));
            }
        }
        catch
        {
            // Fall through to best-effort regex extraction when SQL is partially malformed.
        }

        if (!lineScoped && results.Count == 0)
        {
            foreach (Match match in FallbackReferencedTableRegex.Matches(sql))
            {
                if (!TryParseMultipartObjectReference(match.Groups["target"].Value, out var reference))
                {
                    continue;
                }

                var key = $"{reference.Database ?? "*"}.{reference.Schema ?? "*"}.{reference.Name}";
                if (seen.Add(key))
                {
                    results.Add(reference);
                }
            }
        }

        return results;
    }

    private sealed class StatementAtLineVisitor(int lineNumber) : TSqlFragmentVisitor
    {
        private bool _ambiguous;
        public int StatementCount { get; private set; }
        public TSqlStatement? Target { get; private set; }

        public override void Visit(TSqlStatement node)
        {
            StatementCount++;
            var tokens = node.ScriptTokenStream;
            if (tokens is null || node.FirstTokenIndex < 0 || node.LastTokenIndex < node.FirstTokenIndex
                || node.LastTokenIndex >= tokens.Count || tokens[node.FirstTokenIndex].Line > lineNumber)
            {
                return;
            }

            // Token lines mark their start. The final literal or quoted identifier can span lines.
            var last = tokens[node.LastTokenIndex];
            var endLine = last.Line + (last.Text?.Count(c => c == '\n') ?? 0);
            if (lineNumber > endLine || _ambiguous)
            {
                return;
            }

            // ScriptDom visits parents first. Prefer their nested statement, but a line shared
            // by sibling statements has no reliable owner without an error column.
            if (Target is not null && node.FirstTokenIndex > Target.LastTokenIndex)
            {
                _ambiguous = true;
                Target = null;
                return;
            }
            Target = node;
        }
    }

    internal sealed record ReferencedDatabaseBatch(
        string Database,
        IReadOnlyList<(string? Schema, string Name)> Objects);

    internal sealed record ReferencedObjectScopeResolution(
        IReadOnlyList<ReferencedDatabaseBatch> AllowedBatches,
        IReadOnlyList<(string? Database, string? Schema, string Name)> AllowedReferences,
        IReadOnlyList<string> SkippedNotes);

    internal static ReferencedObjectScopeResolution ResolveReferencedObjectScope(
        IReadOnlyList<(string? Database, string? Schema, string Name)> referencedObjects,
        string currentDatabase,
        SqlServerMcpOptions options)
    {
        var effectiveCurrentDb = string.IsNullOrWhiteSpace(currentDatabase)
            ? SqlServerMcpOptions.NormalizeIdentifier(options.Database)
            : SqlServerMcpOptions.NormalizeIdentifier(currentDatabase);
        var allowedDatabases = options.GetEffectiveAllowedDatabases();
        var batchOrder = new List<string>();
        var objectsByDb = new Dictionary<string, List<(string? Schema, string Name)>>(StringComparer.OrdinalIgnoreCase);
        var seenPerDb = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var allowedReferences = new List<(string? Database, string? Schema, string Name)>();
        var skippedNotes = new List<string>();
        var seenSkippedNotes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var obj in referencedObjects.Take(MaxReferencedObjectsForErrorSuggestions))
        {
            string targetDb;
            if (string.IsNullOrWhiteSpace(obj.Database))
            {
                targetDb = effectiveCurrentDb;
            }
            else
            {
                var requestedDb = SqlServerMcpOptions.NormalizeIdentifier(obj.Database);
                if (requestedDb.Equals(effectiveCurrentDb, StringComparison.OrdinalIgnoreCase))
                {
                    targetDb = effectiveCurrentDb;
                }
                else
                {
                    var display = FormatObjectDisplayName(requestedDb, obj.Schema, obj.Name, effectiveCurrentDb);
                    if (!options.Security.AllowSystemDatabases && SecurityOptions.SystemDatabases.Contains(requestedDb))
                    {
                        var note = $"Skipped column lookup for {display}: database '{requestedDb}' is blocked by allowSystemDatabases=false.";
                        if (seenSkippedNotes.Add(note))
                        {
                            skippedNotes.Add(note);
                        }

                        continue;
                    }

                    var matchedAllowedDb = allowedDatabases.FirstOrDefault(
                        db => db.Equals(requestedDb, StringComparison.OrdinalIgnoreCase));
                    if (matchedAllowedDb is null)
                    {
                        var note = $"Skipped column lookup for {display}: database '{requestedDb}' is not in allowedDatabases.";
                        if (seenSkippedNotes.Add(note))
                        {
                            skippedNotes.Add(note);
                        }

                        continue;
                    }

                    if (!options.Security.AllowCrossDatabase)
                    {
                        var note = $"Skipped column lookup for {display}: cross-database lookup is disabled (allowCrossDatabase=false).";
                        if (seenSkippedNotes.Add(note))
                        {
                            skippedNotes.Add(note);
                        }

                        continue;
                    }

                    targetDb = matchedAllowedDb;
                }
            }

            if (!objectsByDb.TryGetValue(targetDb, out var dbObjects))
            {
                dbObjects = [];
                objectsByDb[targetDb] = dbObjects;
                seenPerDb[targetDb] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                batchOrder.Add(targetDb);
            }

            var objectKey = $"{obj.Schema ?? "*"}.{obj.Name}";
            if (seenPerDb[targetDb].Add(objectKey))
            {
                dbObjects.Add((obj.Schema, obj.Name));
                allowedReferences.Add((targetDb, obj.Schema, obj.Name));
            }
        }

        var batches = batchOrder
            .Select(db => new ReferencedDatabaseBatch(db, objectsByDb[db]))
            .ToArray();
        return new ReferencedObjectScopeResolution(batches, allowedReferences, skippedNotes);
    }

    internal static (string Sql, List<SqlParameter> Parameters) BuildReferencedObjectColumnsQuery(
        IReadOnlyList<(string? Schema, string Name)> referencedObjects)
    {
        var parameters = new List<SqlParameter>(referencedObjects.Count * 2);
        var predicates = new List<string>(referencedObjects.Count);
        var idx = 0;

        foreach (var obj in referencedObjects.Take(MaxReferencedObjectsForErrorSuggestions))
        {
            var objParam = $"@refObj{idx}";
            parameters.Add(new SqlParameter(objParam, SqlDbType.NVarChar, 128)
            {
                Value = obj.Name.Length <= 128 ? obj.Name : obj.Name[..128]
            });

            if (!string.IsNullOrWhiteSpace(obj.Schema))
            {
                var schemaParam = $"@refSchema{idx}";
                parameters.Add(new SqlParameter(schemaParam, SqlDbType.NVarChar, 128)
                {
                    Value = obj.Schema.Length <= 128 ? obj.Schema : obj.Schema[..128]
                });
                predicates.Add($"(S.name = {schemaParam} AND O.name = {objParam})");
            }
            else
            {
                predicates.Add($"(O.name = {objParam})");
            }

            idx++;
        }

        var filterClause = string.Join(" OR ", predicates);
        var sql = $"""
                   SELECT
                       schema_name=S.name,
                       object_name=O.name,
                       column_name=C.name
                   FROM sys.columns C
                   INNER JOIN sys.objects O ON O.object_id=C.object_id
                   INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                   WHERE O.is_ms_shipped=0
                       AND O.type IN (N'U', N'V')
                       AND ({filterClause})
                   ORDER BY S.name, O.name, C.column_id;
                   """;
        return (sql, parameters);
    }

    private static bool TryParseMultipartObjectReference(
        string raw,
        out (string? Database, string? Schema, string Name) reference)
    {
        reference = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        var parts = new List<(string Value, bool WasBracketed)>(3);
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
                var sb = new StringBuilder();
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
                    return false;
                }

                while (index < trimmed.Length && char.IsWhiteSpace(trimmed[index]))
                {
                    index++;
                }

                if (index < trimmed.Length && trimmed[index] != '.')
                {
                    return false;
                }

                parts.Add((sb.ToString().Trim(), true));
            }
            else
            {
                var start = index;
                while (index < trimmed.Length && trimmed[index] != '.')
                {
                    if (trimmed[index] is '[' or ']')
                    {
                        return false;
                    }

                    index++;
                }

                parts.Add((trimmed[start..index].Trim(), false));
            }

            if (index >= trimmed.Length)
            {
                break;
            }

            index++;
        }

        if (parts.Count == 0 || parts.Count > 3)
        {
            return false;
        }

        string? database = null;
        string? schema = null;
        (string Value, bool WasBracketed) namePart;

        if (parts.Count == 1)
        {
            namePart = parts[0];
        }
        else if (parts.Count == 2)
        {
            if (string.IsNullOrWhiteSpace(parts[0].Value))
            {
                return false;
            }

            schema = parts[0].Value;
            namePart = parts[1];
        }
        else
        {
            if (string.IsNullOrWhiteSpace(parts[0].Value))
            {
                return false;
            }

            database = parts[0].Value;
            schema = string.IsNullOrWhiteSpace(parts[1].Value) ? null : parts[1].Value;
            namePart = parts[2];
        }

        var name = namePart.Value;
        if (string.IsNullOrWhiteSpace(name)
            || name.StartsWith('#')
            || name.StartsWith('@')
            || (!namePart.WasBracketed && SqlIdentifierKeywords.Contains(name)))
        {
            return false;
        }

        reference = (database, schema, name);
        return true;
    }

    private sealed class ReferencedObjectCollector : TSqlFragmentVisitor
    {
        private readonly List<(string? Database, string? Schema, string Name)> _results;
        private readonly HashSet<string> _seen;
        private readonly HashSet<string> _cteNames;

        public ReferencedObjectCollector(
            List<(string? Database, string? Schema, string Name)> results,
            HashSet<string> seen,
            HashSet<string> cteNames)
        {
            _results = results;
            _seen = seen;
            _cteNames = cteNames;
        }

        public override void ExplicitVisit(CommonTableExpression node)
        {
            if (!string.IsNullOrWhiteSpace(node.ExpressionName?.Value))
            {
                _cteNames.Add(node.ExpressionName.Value);
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(NamedTableReference node)
        {
            if (!string.IsNullOrWhiteSpace(node.SchemaObject?.ServerIdentifier?.Value))
            {
                base.ExplicitVisit(node);
                return;
            }

            var baseName = node.SchemaObject?.BaseIdentifier?.Value;
            if (!string.IsNullOrWhiteSpace(baseName)
                && !baseName.StartsWith('#')
                && !baseName.StartsWith('@'))
            {
                var databaseName = node.SchemaObject?.DatabaseIdentifier?.Value;
                var schemaName = node.SchemaObject?.SchemaIdentifier?.Value;
                var normalizedDatabase = string.IsNullOrWhiteSpace(databaseName) ? null : databaseName;
                var normalizedSchema = string.IsNullOrWhiteSpace(schemaName) ? null : schemaName;
                if (!(normalizedDatabase is null && normalizedSchema is null && _cteNames.Contains(baseName)))
                {
                    var key = $"{normalizedDatabase ?? "*"}.{normalizedSchema ?? "*"}.{baseName}";
                    if (_seen.Add(key))
                    {
                        _results.Add((normalizedDatabase, normalizedSchema, baseName));
                    }
                }
            }

            base.ExplicitVisit(node);
        }
    }

    internal static string[] RankColumnSuggestions(
        string requested,
        IEnumerable<(string? Database, string Schema, string ObjectName, string ColumnName)> rows,
        IReadOnlyCollection<(string? Database, string? Schema, string Name)>? referencedObjects = null,
        string? currentDatabase = null)
    {
        var requestedColumns = string.IsNullOrWhiteSpace(requested) ? [] : new[] { requested.Trim() };
        return RankColumnSuggestions(requestedColumns, rows, referencedObjects, currentDatabase);
    }

    internal static string[] RankColumnSuggestions(
        IReadOnlyList<string> requestedColumns,
        IEnumerable<(string? Database, string Schema, string ObjectName, string ColumnName)> rows,
        IReadOnlyCollection<(string? Database, string? Schema, string Name)>? referencedObjects = null,
        string? currentDatabase = null,
        IReadOnlyList<string>? skippedNotes = null)
    {
        var normalizedRequested = requestedColumns
            .Where(col => !string.IsNullOrWhiteSpace(col))
            .Select(col => col.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxInvalidColumnsForErrorSuggestions)
            .ToArray();

        if (normalizedRequested.Length == 0)
        {
            return skippedNotes is { Count: > 0 }
                ? skippedNotes.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                : [];
        }

        var hasReferencedScope = (referencedObjects is { Count: > 0 }) || (skippedNotes is { Count: > 0 });
        var allRows = rows.ToList();
        var candidatePool = hasReferencedScope
            ? (referencedObjects is { Count: > 0 }
                ? allRows.Where(row => referencedObjects.Any(r => MatchesReferencedObject(row, r, currentDatabase))).ToList()
                : [])
            : allRows;

        var minScore = hasReferencedScope
            ? ReferencedColumnCandidateThreshold
            : UnscopedColumnCandidateThreshold;
        var maxCandidatesPerColumn = normalizedRequested.Length == 1 ? 8 : 5;
        var suggestions = new List<string>();
        var anyMissingHighMatch = false;

        foreach (var req in normalizedRequested)
        {
            var requestedTokens = req
                .Split('_', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(t => t.Length >= 3)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var scored = candidatePool
                .Select(row =>
                {
                    var distance = ComputeLevenshteinDistance(
                        req.ToUpperInvariant(),
                        row.ColumnName.ToUpperInvariant());
                    var maxLength = Math.Max(req.Length, row.ColumnName.Length);
                    var similarity = maxLength == 0 ? 1.0 : 1.0 - (double)distance / maxLength;
                    var containsBoost = row.ColumnName.Contains(req, StringComparison.OrdinalIgnoreCase)
                                        || req.Contains(row.ColumnName, StringComparison.OrdinalIgnoreCase)
                        ? 0.25
                        : 0;
                    var tokenBoost = requestedTokens.Count > 0
                        && row.ColumnName
                            .Split('_', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Any(t => requestedTokens.Contains(t))
                        ? 0.15
                        : 0;
                    return new
                    {
                        row.Database,
                        row.Schema,
                        row.ObjectName,
                        row.ColumnName,
                        Score = similarity + containsBoost + tokenBoost
                    };
                })
                .Where(candidate => candidate.Score >= minScore)
                .OrderByDescending(candidate => candidate.Score)
                .ThenBy(candidate => candidate.Database ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(candidate => candidate.Schema, StringComparer.OrdinalIgnoreCase)
                .ThenBy(candidate => candidate.ObjectName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(candidate => candidate.ColumnName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var topScore = scored.Count > 0 ? scored[0].Score : 0.0;
            if (topScore < HighSimilarityColumnThreshold)
            {
                anyMissingHighMatch = true;
            }

            var topCandidates = scored
                .Select(candidate => FormatColumnDisplayName(
                    candidate.Database,
                    candidate.Schema,
                    candidate.ObjectName,
                    candidate.ColumnName,
                    currentDatabase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(maxCandidatesPerColumn)
                .ToArray();

            if (normalizedRequested.Length == 1)
            {
                suggestions.AddRange(topCandidates);
            }
            else if (topCandidates.Length > 0)
            {
                suggestions.Add($"Invalid column '{req}' -> {string.Join(", ", topCandidates)}");
            }
        }

        if (hasReferencedScope && anyMissingHighMatch && referencedObjects is { Count: > 0 })
        {
            AppendReferencedTableColumnDetails(suggestions, candidatePool, referencedObjects, currentDatabase);
        }

        if (skippedNotes is { Count: > 0 })
        {
            foreach (var note in skippedNotes)
            {
                if (!string.IsNullOrWhiteSpace(note)
                    && !suggestions.Contains(note, StringComparer.OrdinalIgnoreCase))
                {
                    suggestions.Add(note);
                }
            }
        }

        return suggestions.ToArray();
    }

    private static void AppendReferencedTableColumnDetails(
        List<string> suggestions,
        List<(string? Database, string Schema, string ObjectName, string ColumnName)> candidatePool,
        IReadOnlyCollection<(string? Database, string? Schema, string Name)> referencedObjects,
        string? currentDatabase)
    {
        var tableEntries = new List<(string DisplayName, List<string> Columns)>();
        var seenTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unmatchedRefs = new List<string>();

        foreach (var refObj in referencedObjects)
        {
            var matchingRows = candidatePool
                .Where(row => MatchesReferencedObject(row, refObj, currentDatabase))
                .ToList();

            if (matchingRows.Count == 0)
            {
                var refDisplay = FormatObjectDisplayName(refObj.Database, refObj.Schema, refObj.Name, currentDatabase);
                if (seenTables.Add(refDisplay))
                {
                    unmatchedRefs.Add(refDisplay);
                }

                continue;
            }

            foreach (var tableGroup in matchingRows.GroupBy(
                         r => (
                             Database: string.IsNullOrWhiteSpace(r.Database) ? currentDatabase : r.Database,
                             r.Schema,
                             r.ObjectName),
                         new TableKeyComparer()))
            {
                var displayName = FormatObjectDisplayName(
                    tableGroup.Key.Database,
                    tableGroup.Key.Schema,
                    tableGroup.Key.ObjectName,
                    currentDatabase);
                if (!seenTables.Add(displayName))
                {
                    continue;
                }

                var distinctColumns = new List<string>();
                var seenCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var colRow in tableGroup)
                {
                    if (seenCols.Add(colRow.ColumnName))
                    {
                        distinctColumns.Add(colRow.ColumnName);
                    }
                }

                tableEntries.Add((displayName, distinctColumns));
            }
        }

        var inlinedTotalColumns = 0;
        foreach (var (displayName, columns) in tableEntries)
        {
            var columnCount = columns.Count;
            if (columnCount <= InlineTableColumnLimit && inlinedTotalColumns + columnCount <= InlineTotalColumnLimit)
            {
                inlinedTotalColumns += columnCount;
                suggestions.Add($"{displayName} columns ({columnCount}): {string.Join(", ", columns)}");
            }
            else if (columnCount > InlineTableColumnLimit)
            {
                suggestions.Add(
                    $"{displayName} has {columnCount} columns (> {InlineTableColumnLimit} inline limit); call describe_table for {displayName} to inspect available columns.");
            }
            else
            {
                suggestions.Add(
                    $"{displayName} has {columnCount} columns (exceeds {InlineTotalColumnLimit} total inline column limit); call describe_table for {displayName} to inspect available columns.");
            }
        }

        foreach (var unmatchedDisplay in unmatchedRefs.Take(3))
        {
            suggestions.Add($"Call describe_table for {unmatchedDisplay} to inspect available columns.");
        }
    }

    private static bool MatchesReferencedObject(
        (string? Database, string Schema, string ObjectName, string ColumnName) row,
        (string? Database, string? Schema, string Name) reference,
        string? currentDatabase)
    {
        if (!string.Equals(reference.Name, row.ObjectName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (reference.Schema is not null
            && !string.Equals(reference.Schema, row.Schema, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var effectiveRefDb = string.IsNullOrWhiteSpace(reference.Database) ? currentDatabase : reference.Database;
        var effectiveRowDb = string.IsNullOrWhiteSpace(row.Database) ? currentDatabase : row.Database;
        if (!string.IsNullOrWhiteSpace(effectiveRefDb) || !string.IsNullOrWhiteSpace(effectiveRowDb))
        {
            return string.Equals(effectiveRefDb, effectiveRowDb, StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private static string FormatObjectDisplayName(
        string? database,
        string? schema,
        string objectName,
        string? currentDatabase)
    {
        var includeDatabase = !string.IsNullOrWhiteSpace(database)
            && !string.Equals(database, currentDatabase, StringComparison.OrdinalIgnoreCase);
        if (includeDatabase)
        {
            return string.IsNullOrWhiteSpace(schema)
                ? $"{database}..{objectName}"
                : $"{database}.{schema}.{objectName}";
        }

        return string.IsNullOrWhiteSpace(schema)
            ? objectName
            : $"{schema}.{objectName}";
    }

    private static string FormatColumnDisplayName(
        string? database,
        string schema,
        string objectName,
        string columnName,
        string? currentDatabase)
    {
        var objectDisplay = FormatObjectDisplayName(database, schema, objectName, currentDatabase);
        return $"{objectDisplay}.{columnName}";
    }

    private sealed class TableKeyComparer : IEqualityComparer<(string? Database, string Schema, string ObjectName)>
    {
        public bool Equals(
            (string? Database, string Schema, string ObjectName) x,
            (string? Database, string Schema, string ObjectName) y)
        {
            return string.Equals(x.Database, y.Database, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Schema, y.Schema, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.ObjectName, y.ObjectName, StringComparison.OrdinalIgnoreCase);
        }

        public int GetHashCode((string? Database, string Schema, string ObjectName) obj)
        {
            return HashCode.Combine(
                obj.Database is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Database),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Schema),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ObjectName));
        }
    }

    public async Task<object> DescribeTableAsync(
        string schema,
        string name,
        string? mode,
        string[]? selectedColumns,
        bool? includeIndexes,
        bool? includeConstraints,
        bool? includeForeignKeys,
        bool? includeDefaults,
        bool? includeDescriptions,
        CancellationToken cancellationToken,
        string? columnPattern = null,
        bool? includeTriggers = null)
    {
        var preset = BuildDescribeTablePreset(mode);
        var effectiveIncludeIndexes = includeIndexes ?? preset.IncludeIndexes;
        var effectiveIncludeConstraints = includeConstraints ?? preset.IncludeConstraints;
        var effectiveIncludeForeignKeys = includeForeignKeys ?? preset.IncludeForeignKeys;
        var effectiveIncludeDefaults = includeDefaults ?? preset.IncludeDefaults;
        var effectiveIncludeDescriptions = includeDescriptions ?? preset.IncludeDescriptions;
        var effectiveIncludeTriggers = includeTriggers ?? preset.IncludeTriggers;
        var resolution = await GetStructureObjectAsync(schema, name, cancellationToken);
        var dbObject = resolution.Object;
        var rows = await LoadColumnsAsync(dbObject.ObjectId, cancellationToken);
        var (columns, columnSelection) = FormatDescribeColumns(
            rows, preset.Mode == "compact", effectiveIncludeDefaults, effectiveIncludeDescriptions,
            selectedColumns, columnPattern);

        return new
        {
            schema = dbObject.Schema,
            name = dbObject.Name,
            type = ObjectTypeMapper.ToPublicType(dbObject.Type),
            typeDesc = dbObject.TypeDesc,
            description = effectiveIncludeDescriptions ? dbObject.Description : null,
            resolution = BuildResolutionInfo(resolution),
            mode = preset.Mode,
            includes = new
            {
                indexes = effectiveIncludeIndexes,
                constraints = effectiveIncludeConstraints,
                foreignKeys = effectiveIncludeForeignKeys,
                defaults = effectiveIncludeDefaults,
                descriptions = effectiveIncludeDescriptions,
                triggers = effectiveIncludeTriggers
            },
            columnCount = columns.Length,
            totalColumnCount = columnSelection is null ? (int?)null : rows.Count,
            columnSelection,
            columns,
            indexes = effectiveIncludeIndexes ? await GetIndexesCoreAsync(dbObject.ObjectId, cancellationToken) : null,
            constraints = effectiveIncludeConstraints ? await GetConstraintsCoreAsync(dbObject.ObjectId, cancellationToken) : null,
            foreignKeys = effectiveIncludeForeignKeys ? await GetForeignKeysCoreAsync(dbObject.ObjectId, cancellationToken) : null,
            triggers = effectiveIncludeTriggers ? await GetTriggersCoreAsync(dbObject.ObjectId, cancellationToken) : null
        };
    }

    public Task<object> GetObjectOverviewAsync(
        string schema,
        string name,
        bool includeColumns,
        bool includeIndexes,
        bool includeDependencies,
        CancellationToken cancellationToken)
        => GetObjectOverviewCoreAsync(schema, name, includeColumns, includeIndexes, includeDependencies,
            includeTextMatches: true, cancellationToken);

    private async Task<object> GetObjectOverviewCoreAsync(
        string schema,
        string name,
        bool includeColumns,
        bool includeIndexes,
        bool includeDependencies,
        bool includeTextMatches,
        CancellationToken cancellationToken)
    {
        var structureResolution = MapStructureObjectName(name) is not null
            ? await GetStructureObjectAsync(schema, name, cancellationToken)
            : null;
        var dbObject = structureResolution?.Object
            ?? await GetObjectAsync(
                schema,
                name,
                ["U", "V", "P", "PC", "FN", "IF", "TF", "FS", "FT", "TR"],
                cancellationToken);

        var id = dbObject.ObjectId;
        return await BuildObjectOverviewAsync(
            dbObject, structureResolution is null ? null : BuildResolutionInfo(structureResolution),
            () => GetStorageSummaryAsync(id, cancellationToken),
            async () => new OverviewStructure(
                includeColumns ? await GetColumnsAsync(id, cancellationToken) : null,
                includeIndexes ? await GetIndexesCoreAsync(id, cancellationToken) : null,
                await GetConstraintsCoreAsync(id, cancellationToken),
                await GetForeignKeysCoreAsync(id, cancellationToken),
                await GetTriggersCoreAsync(id, cancellationToken)),
            includeDependencies ? () => StartDependencyReads(dbObject, "both", includeTextMatches, cancellationToken) : null,
            cancellationToken);
    }

    internal sealed record OverviewStructure(
        object[]? Columns, object[]? Indexes, object Constraints, object[] ForeignKeys, object[] Triggers);

    internal static async Task<object> BuildObjectOverviewAsync(
        DbObjectInfo dbObject, object? resolution,
        Func<Task<object?>> readStorage,
        Func<Task<OverviewStructure>> readStructure,
        Func<DependencyReads>? readDependencies,
        CancellationToken cancellationToken)
    {
        var unavailableSections = new List<object>();
        var isTableOrView = dbObject.Type is "U" or "V";
        var storage = isTableOrView ? readStorage() : null;
        if (storage is not null && !await IsAvailableAsync("storage", [storage]))
            storage = null;

        var structure = isTableOrView ? await readStructure() : null;
        var dependencies = readDependencies?.Invoke();
        if (dependencies is not null && !await IsAvailableAsync("dependencies", dependencies.Tasks))
            dependencies = null;

        cancellationToken.ThrowIfCancellationRequested();

        return new
        {
            schema = dbObject.Schema,
            name = dbObject.Name,
            type = ObjectTypeMapper.ToPublicType(dbObject.Type),
            typeDesc = dbObject.TypeDesc,
            description = dbObject.Description,
            createDate = dbObject.CreateDate,
            modifyDate = dbObject.ModifyDate,
            resolution,
            storage = storage?.Result,
            columns = structure?.Columns,
            indexes = structure?.Indexes,
            constraints = structure?.Constraints,
            foreignKeys = structure?.ForeignKeys,
            triggers = structure?.Triggers,
            dependencies = dependencies?.ToResult(dbObject),
            incomplete = unavailableSections.Count != 0,
            unavailableSections
        };

        async Task<bool> IsAvailableAsync(string section, IEnumerable<Task> reads)
        {
            // Handle denials before WhenAll so they cannot mask a sibling failure or cancellation.
            var errors = await Task.WhenAll(reads.Select(async read =>
            {
                try
                {
                    await read;
                    return (int?)null;
                }
                catch (SqlMcpException ex) when (ex.ErrorCode == ErrorCodes.SqlServerPermissionRequired
                    && ex.SqlErrorNumber is 229 or 262 or 297 or 300)
                {
                    return ex.SqlErrorNumber;
                }
            }));
            cancellationToken.ThrowIfCancellationRequested();
            if (errors.FirstOrDefault(e => e.HasValue) is not int sqlErrorNumber)
                return true;

            unavailableSections.Add(new { section, errorCode = ErrorCodes.SqlServerPermissionRequired, sqlErrorNumber });
            return false;
        }
    }

    private static string FindColumnFingerprint(string column, bool exact) =>
        ComputeSha256Hex($"find_column\n{column}\n{exact}");

    public async Task<object> FindColumnAsync(
        string column,
        bool exact,
        int? limit,
        string? cursor,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(column))
        {
            throw new SqlMcpException(ErrorCodes.ColumnNotFound, "column is required.");
        }

        var effectiveLimit = _options.Limits.ClampRows(limit);
        var fingerprint = FindColumnFingerprint(column, exact);
        var offset = DecodeCursor(cursor, fingerprint);
        var queryLimit = effectiveLimit + 1;
        var sql = $"""
                   SELECT
                       schema_name=S.name,
                       object_name=O.name,
                       object_type=O.type,
                       object_type_desc=O.type_desc,
                       column_name=C.name,
                       data_type=T.name,
                       max_length=C.max_length,
                       precision=C.precision,
                       scale=C.scale,
                       is_nullable=C.is_nullable,
                       column_id=C.column_id,
                       description=CONVERT(NVARCHAR(4000), EP.value)
                   FROM sys.columns C
                   INNER JOIN sys.objects O ON O.object_id=C.object_id
                   INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                   INNER JOIN sys.types T ON T.user_type_id=C.user_type_id
                   LEFT JOIN sys.extended_properties EP ON EP.class=1
                       AND EP.major_id=C.object_id
                       AND EP.minor_id=C.column_id
                       AND EP.name=N'MS_Description'
                   WHERE O.type IN (N'U', N'V')
                       AND O.is_ms_shipped=0
                       AND C.name {(exact ? "= @column" : "LIKE @column")}
                   ORDER BY C.name, S.name, O.name, C.column_id
                   OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY;
                   """;

        var parameterValue = exact ? column : $"%{column}%";
        var rows = await QueryAsync(
            sql,
            [
                new("@limit", SqlDbType.Int) { Value = queryLimit },
                new("@offset", SqlDbType.Int) { Value = offset },
                new("@column", SqlDbType.NVarChar, 256) { Value = parameterValue }
            ],
            reader => new
            {
                schema = reader.GetString("schema_name"),
                objectName = reader.GetString("object_name"),
                objectType = ObjectTypeMapper.ToPublicType(reader.GetString("object_type")),
                objectTypeDesc = reader.GetString("object_type_desc"),
                columnName = reader.GetString("column_name"),
                dataType = reader.GetString("data_type"),
                maxLengthBytes = NormalizeMaxLengthBytes(reader.GetInt16("max_length")),
                maxLengthCharacters = NormalizeMaxLengthCharacters(reader.GetInt16("max_length"), reader.GetString("data_type")),
                precision = reader.GetByte("precision"),
                scale = reader.GetByte("scale"),
                nullable = reader.GetBoolean("is_nullable"),
                ordinal = reader.GetInt32("column_id"),
                description = reader.GetNullableString("description")
            },
            cancellationToken);

        var items = rows.Take(effectiveLimit).ToArray();
        var hasMore = rows.Count > effectiveLimit;
        var nextCursor = hasMore ? EncodeCursor(offset + items.Length, fingerprint) : null;
        var hint = hasMore
            ? "Use nextRequest.cursor for the next page, or narrow the column search."
            : null;

        return new
        {
            items,
            count = items.Length,
            limit = effectiveLimit,
            cursor,
            nextCursor,
            hasMore,
            truncated = hasMore,
            resultInfo = BuildResultInfo(items.Length, effectiveLimit, hasMore, hint, hasMore ? "page" : null),
            nextRequest = hasMore
                ? new { connection = _options.ConnectionName, database = _connectionFactory.CurrentDatabase,
                    column, exact, limit = effectiveLimit, cursor = nextCursor }
                : null,
            hint
        };
    }

    public async Task<object> ProfileColumnAsync(
        string schema,
        string name,
        string column,
        string? expectedFormat,
        int sampleLimit,
        CancellationToken cancellationToken)
    {
        if (!IsSafeIdentifier(column))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Invalid column identifier.", column);
        }

        var normalizedFormat = string.IsNullOrWhiteSpace(expectedFormat)
            ? null
            : expectedFormat.Trim().ToLowerInvariant();
        if (normalizedFormat is not (null or "json" or "numeric" or "csv"))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "expectedFormat must be json, numeric, or csv.");
        }

        var effectiveSampleLimit = Math.Clamp(sampleLimit, 0, 20);
        var resolution = await GetStructureObjectAsync(schema, name, cancellationToken);
        var dbObject = resolution.Object;
        const string metadataSql = """
                                   SELECT TOP 1
                                       data_type=T.name,
                                       max_length=C.max_length,
                                       precision=C.precision,
                                       scale=C.scale,
                                       is_nullable=C.is_nullable
                                   FROM sys.columns C
                                   INNER JOIN sys.types T ON T.user_type_id=C.user_type_id
                                   WHERE C.object_id=@objectId AND C.name=@column;
                                   """;
        var metadataRows = await QueryAsync(
            metadataSql,
            [
                new("@objectId", SqlDbType.Int) { Value = dbObject.ObjectId },
                new("@column", SqlDbType.NVarChar, 128) { Value = column }
            ],
            reader => new ProfileColumnMetadata(
                reader.GetString("data_type"),
                reader.GetInt16("max_length"),
                reader.GetByte("precision"),
                reader.GetByte("scale"),
                reader.GetBoolean("is_nullable")),
            cancellationToken);
        var metadata = metadataRows.SingleOrDefault()
            ?? throw new SqlMcpException(
                ErrorCodes.ColumnNotFound,
                $"Column '{dbObject.Schema}.{dbObject.Name}.{column}' was not found.");

        var qualifiedObject = $"{QuoteIdentifier(dbObject.Schema)}.{QuoteIdentifier(dbObject.Name)}";
        var quotedColumn = QuoteIdentifier(column);
        var textExpression = $"CONVERT(NVARCHAR(MAX), {quotedColumn})";
        var declaredMaxCharacters = NormalizeMaxLengthCharacters(metadata.MaxLength, metadata.DataType);
        var atLimitExpression = declaredMaxCharacters is > 0
            ? $"CASE WHEN LEN({textExpression}) >= @declaredMaxCharacters THEN 1 ELSE 0 END"
            : "0";
        var invalidExpression = normalizedFormat switch
        {
            "json" => $"CASE WHEN {quotedColumn} IS NOT NULL AND NULLIF(LTRIM(RTRIM({textExpression})), N'') IS NOT NULL AND ISJSON({textExpression})=0 THEN 1 ELSE 0 END",
            "numeric" => $"CASE WHEN {quotedColumn} IS NOT NULL AND NULLIF(LTRIM(RTRIM({textExpression})), N'') IS NOT NULL AND TRY_CONVERT(DECIMAL(38,10), {textExpression}) IS NULL THEN 1 ELSE 0 END",
            "csv" => $"CASE WHEN {quotedColumn} IS NOT NULL AND (LEN({textExpression})-LEN(REPLACE({textExpression}, N'\"', N'')))%2<>0 THEN 1 ELSE 0 END",
            _ => "0"
        };
        var aggregateSql = $"""
                            SELECT
                                total_count=COUNT_BIG(1),
                                null_count=SUM(CONVERT(BIGINT, CASE WHEN {quotedColumn} IS NULL THEN 1 ELSE 0 END)),
                                empty_count=SUM(CONVERT(BIGINT, CASE WHEN {quotedColumn} IS NOT NULL AND LEN(LTRIM(RTRIM({textExpression})))=0 THEN 1 ELSE 0 END)),
                                min_length=MIN(CASE WHEN {quotedColumn} IS NULL THEN NULL ELSE LEN({textExpression}) END),
                                max_length=MAX(CASE WHEN {quotedColumn} IS NULL THEN NULL ELSE LEN({textExpression}) END),
                                avg_length=AVG(CONVERT(DECIMAL(18,2), CASE WHEN {quotedColumn} IS NULL THEN NULL ELSE LEN({textExpression}) END)),
                                at_limit_count=SUM(CONVERT(BIGINT, {atLimitExpression})),
                                invalid_format_count=SUM(CONVERT(BIGINT, {invalidExpression}))
                            FROM {qualifiedObject};
                            """;
        var aggregateParameters = declaredMaxCharacters is > 0
            ? new[] { new SqlParameter("@declaredMaxCharacters", SqlDbType.Int) { Value = declaredMaxCharacters.Value } }
            : [];
        var aggregate = (await QueryAsync(
            aggregateSql,
            aggregateParameters,
            reader => new
            {
                totalCount = GetNullableInt64(reader, "total_count") ?? 0,
                nullCount = GetNullableInt64(reader, "null_count") ?? 0,
                emptyCount = GetNullableInt64(reader, "empty_count") ?? 0,
                minLength = reader.GetNullableInt32("min_length"),
                maxLength = reader.GetNullableInt32("max_length"),
                averageLength = GetNullableDecimal(reader, "avg_length"),
                atLimitCount = GetNullableInt64(reader, "at_limit_count") ?? 0,
                invalidFormatCount = GetNullableInt64(reader, "invalid_format_count") ?? 0
            },
            cancellationToken)).Single();
        var distributionSql = $"""
                              SELECT TOP (100)
                                  value_length=LEN({textExpression}),
                                  value_count=COUNT_BIG(1)
                              FROM {qualifiedObject}
                              WHERE {quotedColumn} IS NOT NULL
                              GROUP BY LEN({textExpression})
                              ORDER BY value_length;
                              """;
        var distribution = await QueryAsync(
            distributionSql,
            [],
            reader => new
            {
                length = reader.GetNullableInt32("value_length"),
                count = GetNullableInt64(reader, "value_count") ?? 0
            },
            cancellationToken);
        var sampleSql = $"""
                        SELECT TOP (@sampleLimit)
                            sample_value=LEFT({textExpression}, @maxTextLength),
                            value_length=LEN({textExpression})
                        FROM {qualifiedObject}
                        WHERE {quotedColumn} IS NOT NULL
                        ORDER BY LEN({textExpression}) DESC, LEFT({textExpression}, @maxTextLength);
                        """;
        var samples = effectiveSampleLimit == 0
            ? []
            : await QueryAsync(
                sampleSql,
                [
                    new("@sampleLimit", SqlDbType.Int) { Value = effectiveSampleLimit },
                    new("@maxTextLength", SqlDbType.Int) { Value = _options.Limits.MaxTextLength }
                ],
                reader => new
                {
                    value = reader.GetNullableString("sample_value"),
                    length = reader.GetNullableInt32("value_length")
                },
                cancellationToken);

        return new
        {
            schema = dbObject.Schema,
            name = dbObject.Name,
            column,
            resolution = BuildResolutionInfo(resolution),
            dataType = metadata.DataType,
            maxLengthBytes = NormalizeMaxLengthBytes(metadata.MaxLength),
            maxLengthCharacters = declaredMaxCharacters,
            metadata.Precision,
            metadata.Scale,
            nullable = metadata.Nullable,
            statistics = aggregate,
            lengthDistribution = distribution,
            lengthDistributionTruncated = distribution.Count >= 100,
            expectedFormat = normalizedFormat,
            formatCheck = normalizedFormat == "csv"
                ? "csv_unbalanced_quotes"
                : normalizedFormat,
            samples,
            sampleLimit = effectiveSampleLimit
        };
    }

    public async Task<object> GetIndexesAsync(string schema, string name, CancellationToken cancellationToken)
    {
        var resolution = await GetStructureObjectAsync(schema, name, cancellationToken);
        var dbObject = resolution.Object;
        return new
        {
            schema = dbObject.Schema,
            name = dbObject.Name,
            resolution = BuildResolutionInfo(resolution),
            indexes = await GetIndexesCoreAsync(dbObject.ObjectId, cancellationToken)
        };
    }

    public async Task<object> GetConstraintsAsync(string schema, string name, CancellationToken cancellationToken)
    {
        var resolution = await GetStructureObjectAsync(schema, name, cancellationToken);
        var dbObject = resolution.Object;
        return new
        {
            schema = dbObject.Schema,
            name = dbObject.Name,
            resolution = BuildResolutionInfo(resolution),
            constraints = await GetConstraintsCoreAsync(dbObject.ObjectId, cancellationToken)
        };
    }

    public async Task<object> GetForeignKeysAsync(string schema, string name, CancellationToken cancellationToken)
    {
        var resolution = await GetStructureObjectAsync(schema, name, cancellationToken);
        var dbObject = resolution.Object;
        return new
        {
            schema = dbObject.Schema,
            name = dbObject.Name,
            resolution = BuildResolutionInfo(resolution),
            foreignKeys = await GetForeignKeysCoreAsync(dbObject.ObjectId, cancellationToken)
        };
    }

    public async Task<object> SearchSqlModulesAsync(
        string keyword,
        string[]? objectTypes,
        int? limit,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var terms = SplitKeyword(keyword);
        if (terms.Count == 0)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "keyword is required.");
        }

        var objectTypeCodes = ObjectTypeMapper.MapModuleTypes(objectTypes);
        var effectiveLimit = _options.Limits.ClampRows(limit);
        var fingerprint = ComputeSha256Hex($"search_sql_modules\n{keyword}\n{string.Join(",", objectTypeCodes)}");
        var offset = DecodeCursor(cursor, fingerprint);
        var parameters = new List<SqlParameter>
        {
            new("@limit", SqlDbType.Int) { Value = effectiveLimit + 1 },
            new("@offset", SqlDbType.Int) { Value = offset }
        };

        var termPredicates = new List<string>();
        for (var i = 0; i < terms.Count; i++)
        {
            var parameterName = $"@term{i}";
            parameters.Add(new SqlParameter(parameterName, SqlDbType.NVarChar, 4000) { Value = terms[i] });
            termPredicates.Add($"CHARINDEX({parameterName}, M.definition) > 0");
        }

        var typePredicates = BuildInPredicate("O.type", "type", objectTypeCodes, parameters);
        var sql = $"""
                   SELECT
                       schema_name=S.name,
                       object_name=O.name,
                       object_type=O.type,
                       object_type_desc=O.type_desc,
                       definition=M.definition,
                       modify_date=O.modify_date
                   FROM sys.sql_modules M
                   INNER JOIN sys.objects O ON O.object_id=M.object_id
                   INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                   WHERE O.is_ms_shipped=0
                       AND {typePredicates}
                       AND ({string.Join(" OR ", termPredicates)})
                   ORDER BY S.name, O.type, O.name
                   OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY;
                   """;

        var rows = await QueryAsync(
            sql,
            parameters,
            reader =>
            {
                var definition = reader.GetNullableString("definition") ?? string.Empty;
                return new
                {
                    schema = reader.GetString("schema_name"),
                    name = reader.GetString("object_name"),
                    type = ObjectTypeMapper.ToPublicType(reader.GetString("object_type")),
                    typeDesc = reader.GetString("object_type_desc"),
                    matchedSnippet = BuildSnippet(definition, terms[0]),
                    modifyDate = reader.GetDateTime("modify_date")
                };
            },
            cancellationToken);

        var items = rows.Take(effectiveLimit).ToArray();
        var hasMore = rows.Count > effectiveLimit;
        var nextCursor = hasMore ? EncodeCursor(offset + items.Length, fingerprint) : null;

        var hint = hasMore
            ? "Use nextRequest.cursor, objectTypes, or get_module_definition keyword slices."
            : null;

        return new
        {
            items,
            count = items.Length,
            limit = effectiveLimit,
            cursor,
            nextCursor,
            hasMore,
            truncated = hasMore,
            resultInfo = BuildResultInfo(items.Length, effectiveLimit, hasMore, hint, hasMore ? "page" : null),
            nextRequest = hasMore
                ? new { connection = _options.ConnectionName, database = _connectionFactory.CurrentDatabase,
                    keyword, objectTypes, limit = effectiveLimit, cursor = nextCursor }
                : null,
            hint,
            nextActions = ModuleSearchNextActions
        };
    }

    private static void ValidateModuleSelection(bool outline, string? keyword, string[]? keywords,
        int? startLine, int? endLine, int? occurrence)
    {
        if (outline && (keyword is not null || keywords is not null || startLine.HasValue || endLine.HasValue))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid,
                "outline=true cannot be combined with keyword/keywords/startLine/endLine.");
        }

        if (occurrence is <= 0)
            throw V4Config.Invalid("occurrence must be a positive 1-based value.");
        if (startLine is < 1 || endLine is < 1 || startLine > endLine)
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Invalid module definition line range.",
                $"startLine={startLine}, endLine={endLine}",
                "Use 1-based line numbers with startLine less than or equal to endLine.");
    }

    public async Task<object> GetModuleDefinitionAsync(
        string schema,
        string name,
        string? keyword,
        string[]? keywords,
        int? startLine,
        int? endLine,
        int? contextLines,
        int? beforeLines,
        int? afterLines,
        int? maxMatches,
        int? occurrence,
        bool collapseOverlaps,
        bool includeLineNumbers,
        CancellationToken cancellationToken,
        bool outline = false)
    {
        ValidateModuleSelection(outline, keyword, keywords, startLine, endLine, occurrence);
        var module = await GetModuleDefinitionCoreAsync(schema, name, cancellationToken);
        return ProjectModuleDefinition(module, keyword, keywords, startLine, endLine, contextLines, beforeLines,
            afterLines, maxMatches, occurrence, collapseOverlaps, includeLineNumbers, outline);
    }

    private object ProjectModuleDefinition(
        ModuleDefinitionInfo module, string? keyword, string[]? keywords, int? startLine, int? endLine,
        int? contextLines, int? beforeLines, int? afterLines, int? maxMatches, int? occurrence,
        bool collapseOverlaps, bool includeLineNumbers, bool outline)
    {
        var definition = module.Definition;
        if (outline)
        {
            var summary = BuildModuleOutline(module);
            EnsureQueryResultBudget(summary, "Use startLine/endLine to retrieve a smaller section.");
            return summary;
        }

        var slice = BuildModuleDefinitionSlice(
            definition,
            keyword,
            keywords,
            startLine,
            endLine,
            contextLines,
            beforeLines,
            afterLines,
            maxMatches,
            occurrence,
            collapseOverlaps,
            _options.Limits.MaxRows,
            includeLineNumbers);

        var hint = slice.KeywordsTruncated ? "Split searches into groups of at most 20 distinct keywords."
            : slice.MatchesTruncated ? "Use a narrower keyword, a specific occurrence, or a larger maxMatches."
            : slice.Truncated ? "Use a narrower keyword, smaller line range, or lower contextLines."
            : null;

        var result = new
        {
            schema = module.Schema,
            name = module.Name,
            type = module.Type,
            typeDesc = module.TypeDesc,
            createDate = module.CreateDate,
            modifyDate = module.ModifyDate,
            definition = slice.Definition,
            slices = slice.IsPartial ? slice.Slices : null,
            definitionLength = definition.Length,
            definitionSha256 = ComputeSha256Hex(definition),
            lineCount = slice.TotalLines,
            selection = new
            {
                slice.Reason,
                keyword = string.IsNullOrWhiteSpace(keyword) ? null : keyword.Trim(),
                slice.Keywords,
                slice.KeywordsTruncated,
                slice.ContextLines,
                slice.BeforeLines,
                slice.AfterLines,
                slice.MaxMatches,
                slice.TotalMatchingLines,
                slice.MatchesTruncated,
                occurrence = slice.TotalMatchingLines.HasValue ? occurrence : null,
                collapseOverlaps,
                includeLineNumbers,
                slice.StartLine,
                slice.EndLine,
                slice.SelectedLineCount,
                slice.IsPartial,
                slice.Truncated,
                slice.MatchedLines
            },
            resultInfo = BuildResultInfo(
                slice.SelectedLineCount,
                GetModuleDefinitionEffectiveLimit(slice.Reason, _options.Limits.MaxRows),
                slice.Truncated,
                hint,
                slice.Reason,
                new
                {
                    totalLines = slice.TotalLines,
                    slice.IsPartial,
                    slice.StartLine,
                    slice.EndLine,
                    matchedLineCount = slice.MatchedLines.Length
                }),
            hint,
            nextActions = ModuleDefinitionNextActions,
            lines = (object?)null
        };
        EnsureQueryResultBudget(
            result,
            "Use keyword/keywords or startLine/endLine to slice large module definitions within maxResultMb.");
        return result;
    }

    internal static object BuildModuleOutline(ModuleDefinitionInfo module)
    {
        var definition = module.Definition;
        var lines = SplitDefinitionLines(definition);
        var lineCount = lines.Length;
        var visitor = new ModuleOutlineVisitor(definition);
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        var tokens = parser.GetTokenStream(new StringReader(definition), out var lexicalErrors);
        var parseError = lexicalErrors.FirstOrDefault();
        if (parseError is null)
        {
            var fragment = parser.Parse(tokens, out var errors);
            parseError = errors.FirstOrDefault();
            if (parseError is null)
            {
                fragment.Accept(visitor);
            }
        }

        var truncatedSections = new List<string>();
        T[] Limit<T>(string section, IEnumerable<T> items, int limit)
        {
            var result = items.Take(limit + 1).ToArray();
            if (result.Length <= limit)
            {
                return result;
            }

            truncatedSections.Add(section);
            return result[..limit];
        }

        // Scan comments independently so unsupported syntax does not hide navigation hints.
        var commentLines = tokens.Where(t => t.TokenType == TSqlTokenType.SingleLineComment)
            .Select(t => t.Line).ToHashSet();
        var sectionComments = lines
            .Select((line, index) => new { line = index + 1, text = line.Trim() })
            .Where(item => (commentLines.Contains(item.line) || (lexicalErrors.Count > 0 && item.line >= lexicalErrors[0].Line))
                && IsModuleSectionComment(item.text, lines[item.line - 1].StartsWith("--", StringComparison.Ordinal)))
            .Select(item => new { item.line, text = item.text[..Math.Min(120, item.text.Length)] });

        return new
        {
            module.Schema,
            module.Name,
            module.Type,
            module.TypeDesc,
            module.CreateDate,
            module.ModifyDate,
            definition = (string?)null,
            slices = (object?)null,
            lines = (object?)null,
            definitionLength = definition.Length,
            definitionSha256 = ComputeSha256Hex(definition),
            lineCount,
            selection = new { mode = "outline", lineCount, includeLineNumbers = false },
            outline = new
            {
                analysisStatus = parseError is not null ? "parse_failed"
                    : visitor.FirstDynamicSqlLine.HasValue ? "partial_dynamic_sql" : "static_only",
                parseErrorLine = parseError?.Line,
                visitor.FirstDynamicSqlLine,
                parameters = visitor.Parameters,
                tempTables = Limit("tempTables", visitor.TempTables.OrderBy(t => t.Line)
                    .DistinctBy(t => t.Name, StringComparer.OrdinalIgnoreCase), 50),
                tableVariables = Limit("tableVariables", visitor.TableVariables, 50),
                ctes = Limit("ctes", visitor.Ctes, 50),
                calledProcedures = Limit("calledProcedures", visitor.CalledProcedures, 60),
                staticObjectReferences = Limit("staticObjectReferences", visitor.StaticObjectReferences,
                    ModuleOutlineVisitor.ReferenceLimit),
                sectionComments = Limit("sectionComments", sectionComments, 40),
                truncatedSections
            }
        };
    }

    private static bool IsModuleSectionComment(string text, bool topLevel)
    {
        if (!text.StartsWith("--", StringComparison.Ordinal))
        {
            return false;
        }

        return (topLevel && text.Count(char.IsLetterOrDigit) >= 6)
            || Regex.IsMatch(text, @"===|---|###|\d+\.|[一二三四五六七八九十]+、|\bStep",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    }

    private sealed record OutlineReference(string Name, int Line);
    private sealed record OutlineTempTable(string Name, string Kind, int Line);

    private sealed class ModuleOutlineVisitor(string definition) : TSqlFragmentVisitor
    {
        public const int ReferenceLimit = 60;
        private readonly Dictionary<string, int> _firstOffsets = new(StringComparer.Ordinal);
        private readonly SortedList<int, OutlineReference> _references = [];
        private readonly HashSet<string> _cteNames = new(StringComparer.OrdinalIgnoreCase);
        private int _cteEndToken = -1;
        private int _triggerEndToken = -1;
        private NamedTableReference? _aliasTarget;

        public List<object> Parameters { get; } = [];
        public List<OutlineTempTable> TempTables { get; } = [];
        public List<OutlineReference> TableVariables { get; } = [];
        public List<OutlineReference> Ctes { get; } = [];
        public List<OutlineReference> CalledProcedures { get; } = [];
        public IEnumerable<OutlineReference> StaticObjectReferences => _references.Values;
        public int? FirstDynamicSqlLine { get; private set; }

        public override void Visit(ProcedureParameter node)
        {
            Parameters.Add(new
            {
                name = node.VariableName.Value,
                dataType = definition.Substring(node.DataType.StartOffset, node.DataType.FragmentLength),
                hasDefault = node.Value is not null,
                isOutput = node.Modifier == Microsoft.SqlServer.TransactSql.ScriptDom.ParameterModifier.Output,
                line = node.StartLine
            });
        }

        public override void Visit(CreateTableStatement node) =>
            AddTempTable(node.SchemaObjectName, "create_table");

        public override void Visit(SelectStatement node)
        {
            AddTempTable(node.Into, "select_into");
            if (node.Into is { } target)
            {
                AddStaticObject(target);
            }
        }

        private void AddTempTable(SchemaObjectName? target, string kind)
        {
            if (target?.BaseIdentifier.Value is { } name && name.StartsWith('#'))
            {
                TempTables.Add(new(name, kind, target.StartLine));
            }
        }

        public override void Visit(DeclareTableVariableStatement node) =>
            TableVariables.Add(new(node.Body.VariableName.Value, node.StartLine));

        public override void Visit(StatementWithCtesAndXmlNamespaces node)
        {
            if (node.WithCtesAndXmlNamespaces is { } clause)
            {
                _cteNames.Clear();
                _cteNames.UnionWith(clause.CommonTableExpressions.Select(cte => cte.ExpressionName.Value));
                _cteEndToken = node.LastTokenIndex;
            }
        }

        public override void Visit(CommonTableExpression node) =>
            Ctes.Add(new(node.ExpressionName.Value, node.StartLine));

        public override void Visit(TriggerStatementBody node) => _triggerEndToken = node.LastTokenIndex;

        public override void Visit(UpdateDeleteSpecificationBase node)
        {
            if (node.Target is NamedTableReference { SchemaObject.Identifiers.Count: 1 } target
                && node.FromClause?.TableReferences.Any(t => HasAlias(t, target.SchemaObject.BaseIdentifier.Value)) == true)
            {
                _aliasTarget = target;
            }
        }

        // Only the outer FROM can supply the target alias, never a nested query.
        private static bool HasAlias(TableReference source, string name) => source switch
        {
            JoinTableReference join => HasAlias(join.FirstTableReference, name) || HasAlias(join.SecondTableReference, name),
            JoinParenthesisTableReference group => HasAlias(group.Join, name),
            TableReferenceWithAlias table => string.Equals(table.Alias?.Value, name, StringComparison.OrdinalIgnoreCase),
            _ => false
        };

        public override void Visit(NamedTableReference node)
        {
            var name = node.SchemaObject;
            if (node == _aliasTarget) return;
            if (name.Identifiers.Count == 1)
            {
                var id = name.BaseIdentifier.Value;
                if (node.FirstTokenIndex <= _cteEndToken && _cteNames.Contains(id)) return;
                if (node.FirstTokenIndex <= _triggerEndToken &&
                    (id.Equals("inserted", StringComparison.OrdinalIgnoreCase)
                     || id.Equals("deleted", StringComparison.OrdinalIgnoreCase))) return;
            }

            AddStaticObject(name);
        }

        private void AddStaticObject(SchemaObjectName name)
        {
            // ScriptDom can visit the outer query before its CTEs. Keep the earliest
            // offsets in source order, plus one distinct name to signal truncation.
            var offset = name.StartOffset;
            if (name.BaseIdentifier.Value.StartsWith('#')
                || (_references.Count > ReferenceLimit && offset >= _references.Keys[^1]))
            {
                return;
            }

            var display = string.Join(".", name.Identifiers.Select(id =>
                id.Value.Contains('.') ? Identifier.EncodeIdentifier(id.Value) : id.Value));
            if (_firstOffsets.TryGetValue(display, out var previous))
            {
                if (previous <= offset)
                {
                    return;
                }

                _references.Remove(previous);
            }
            else if (_references.Count > ReferenceLimit)
            {
                _firstOffsets.Remove(_references.Values[^1].Name);
                _references.RemoveAt(ReferenceLimit);
            }

            _firstOffsets[display] = offset;
            _references.Add(offset, new(display, name.StartLine));
        }

        private void MarkDynamic(int line) => FirstDynamicSqlLine = Math.Min(FirstDynamicSqlLine ?? line, line);

        public override void Visit(ExecutableStringList node) => MarkDynamic(node.StartLine);

        public override void Visit(OpenQueryTableReference node) => MarkDynamic(node.StartLine);

        public override void Visit(OpenRowsetTableReference node)
        {
            if (node.Query is not null)
            {
                MarkDynamic(node.StartLine);
            }
        }

        public override void Visit(ExecutableProcedureReference node)
        {
            var name = node.ProcedureReference?.ProcedureReference?.Name;
            if (name is not null)
            {
                CalledProcedures.Add(new(string.Join(".", name.Identifiers.Select(id => id.Value)), node.StartLine));
            }

            if (name is null || string.Equals(name.BaseIdentifier.Value, "sp_executesql", StringComparison.OrdinalIgnoreCase))
            {
                MarkDynamic(node.StartLine);
            }
        }
    }

    public async Task<object> ValidateTsqlFileAsync(
        string filePath,
        string? detailLevel,
        CancellationToken cancellationToken)
    {
        var decoded = await SqlFileTextDecoder.ReadSqlFileAsync(filePath, cancellationToken, MaxCompareFileBytes);
        return await ValidateTsqlScriptAsync(decoded.Text, decoded.FullPath, detailLevel, cancellationToken);
    }

    public async Task<object> ValidateTsqlScriptAsync(
        string script,
        string? sourceName,
        string? detailLevel,
        CancellationToken cancellationToken)
    {
        return await ValidateTsqlScriptCoreAsync(
            script,
            sourceName,
            plannedModules: null,
            detailLevel,
            cancellationToken);
    }

    public async Task<object> ValidateDeploymentAsync(
        string filePath,
        string? detailLevel,
        string? diffMode,
        bool includeDiff,
        CancellationToken cancellationToken)
    {
        var file = GetReadableCompareFile(filePath);
        var decoded = await SqlFileTextDecoder.ReadSqlFileAsync(file.FullName, cancellationToken, MaxCompareFileBytes);
        var script = decoded.Text;
        var analysis = TsqlScriptAnalyzer.Analyze(script);
        var validation = await ValidateTsqlScriptCoreAsync(
            script,
            file.FullName,
            plannedModules: null,
            detailLevel,
            cancellationToken);
        var validationElement = JsonSerializer.SerializeToElement(validation, JsonResponse.Options);
        var staticValidationPassed = validationElement.GetProperty("staticValidationPassed").GetBoolean();
        if (analysis.Module is null)
        {
            var notApplicable = EvaluateDeploymentReadiness(staticValidationPassed, "not_applicable");
            var readyToDeployContract = BuildReadyToDeployContract(
                staticValidationPassed,
                notApplicable.DeploymentReady,
                preserveLegacyStaticSemantics: false);
            return new
            {
                validation,
                module = (object?)null,
                targetComparison = new
                {
                    state = notApplicable.TargetComparisonState,
                    compared = notApplicable.TargetCompared
                },
                staticValidationPassed,
                targetDriftDetected = notApplicable.TargetDriftDetected,
                deploymentReady = notApplicable.DeploymentReady,
                readyToDeploy = readyToDeployContract.ReadyToDeploy,
                readyToDeploySemantics = readyToDeployContract.Semantics,
                readyToDeployDeprecated = readyToDeployContract.Deprecated,
                deploymentAssessment = notApplicable,
                nextActions = new[] { "Pass a CREATE OR ALTER procedure, function, view, or trigger file so a target module can be identified and compared." }
            };
        }

        var diffOptions = BuildDiffOutputOptions(
            contextLines: 3,
            diffMode: string.IsNullOrWhiteSpace(diffMode) ? "summary" : diffMode,
            maxHunks: null,
            maxDiffLinesPerSide: null);
        try
        {
            var databaseModule = await GetModuleDefinitionCoreAsync(
                analysis.Module.Schema,
                analysis.Module.Name,
                cancellationToken);
            var comparison = await BuildModuleFileComparisonAsync(
                databaseModule,
                file,
                diffOptions,
                cancellationToken);
            var matched = comparison.DifferenceKind is "exact_match" or "wrapper_only" or "format_only" or "comment_only";
            var state = matched ? "equivalent" : "definition_mismatch";
            var deploymentAssessment = EvaluateDeploymentReadiness(staticValidationPassed, state);
            var readyToDeployContract = BuildReadyToDeployContract(
                staticValidationPassed,
                deploymentAssessment.DeploymentReady,
                preserveLegacyStaticSemantics: false);
            return new
            {
                validation,
                module = analysis.Module,
                targetComparison = new
                {
                    state,
                    compared = true,
                    matched,
                    comparison.DifferenceKind,
                    comparison.Summary,
                    comparison.ChangedLineSummary,
                    comparison.FirstBodyDifference,
                    comparison.DeploymentRisk,
                    diff = new
                    {
                        comparison.Diff.Mode,
                        comparison.Diff.Truncated,
                        comparison.Diff.TotalHunkCount,
                        comparison.Diff.ReturnedHunkCount,
                        comparison.Diff.OmittedHunkCount,
                        hunks = includeDiff ? comparison.Diff.Hunks : null
                    },
                    comparison = includeDiff ? comparison : null
                },
                staticValidationPassed,
                targetDriftDetected = deploymentAssessment.TargetDriftDetected,
                deploymentReady = deploymentAssessment.DeploymentReady,
                readyToDeploy = readyToDeployContract.ReadyToDeploy,
                readyToDeploySemantics = readyToDeployContract.Semantics,
                readyToDeployDeprecated = readyToDeployContract.Deprecated,
                deploymentAssessment,
                deploymentRisk = comparison.DeploymentRisk,
                nextActions = comparison.NextActions
            };
        }
        catch (SqlMcpException ex) when (ex.ErrorCode == ErrorCodes.ObjectNotFound)
        {
            var targetMissing = EvaluateDeploymentReadiness(staticValidationPassed, "target_missing");
            var readyToDeployContract = BuildReadyToDeployContract(
                staticValidationPassed,
                targetMissing.DeploymentReady,
                preserveLegacyStaticSemantics: false);
            return new
            {
                validation,
                module = analysis.Module,
                targetComparison = new
                {
                    state = targetMissing.TargetComparisonState,
                    compared = targetMissing.TargetCompared,
                    matched = false
                },
                staticValidationPassed,
                targetDriftDetected = false,
                deploymentReady = targetMissing.DeploymentReady,
                readyToDeploy = readyToDeployContract.ReadyToDeploy,
                readyToDeploySemantics = readyToDeployContract.Semantics,
                readyToDeployDeprecated = readyToDeployContract.Deprecated,
                deploymentAssessment = targetMissing,
                deploymentRisk = (object?)null,
                nextActions = targetMissing.DeploymentReady
                    ? new[] { "The target module is missing and the local file passed static validation; review and deploy it through your normal controlled deployment process." }
                    : new[] { "Fix static validation errors before deploying the missing target module." }
            };
        }
        catch (SqlMcpException ex) when (ClassifyTargetComparisonFailure(ex) is not null)
        {
            return BuildInconclusiveDeploymentResult(
                validation,
                analysis.Module,
                staticValidationPassed,
                ClassifyTargetComparisonFailure(ex)!);
        }
        catch (SqlException ex) when (ClassifyTargetComparisonFailure(ex) is not null)
        {
            return BuildInconclusiveDeploymentResult(
                validation,
                analysis.Module,
                staticValidationPassed,
                ClassifyTargetComparisonFailure(ex)!);
        }
    }

    internal async Task<object> ValidateTsqlScriptCoreAsync(
        string script,
        string? sourceName,
        IReadOnlySet<string>? plannedModules,
        string? detailLevel,
        CancellationToken cancellationToken,
        Func<TsqlModuleTarget, CancellationToken, Task<ValidationTarget>>? loadTarget = null)
    {
        var normalizedDetailLevel = NormalizeValidationDetailLevel(detailLevel);
        if (string.IsNullOrWhiteSpace(script))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "script is required.");
        }

        if (Encoding.UTF8.GetByteCount(script) > MaxCompareFileBytes)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "T-SQL script is too large.",
                $"Maximum validation size is {MaxCompareFileBytes} bytes.");
        }

        var stopwatch = Stopwatch.StartNew();
        var analysis = TsqlScriptAnalyzer.Analyze(script);
        var diagnostics = analysis.Diagnostics.ToList();
        var referenceValidation = await ValidateTsqlReferencesAsync(
            analysis,
            diagnostics,
            plannedModules,
            cancellationToken);
        loadTarget ??= GetValidationTargetAsync;
        var targets = new List<ValidationTarget>(analysis.Modules.Length);
        foreach (var module in analysis.Modules)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var moduleTarget = await loadTarget(module.Target, cancellationToken);
            targets.Add(moduleTarget);
            if (moduleTarget.Exists)
            {
                AddTargetParameterContractDiagnostics(
                    module.Parameters,
                    moduleTarget.Parameters,
                    diagnostics,
                    analysis.Modules.Length > 1 ? module.Target : null);
            }
        }

        var target = targets.FirstOrDefault();
        var errorCount = diagnostics.Count(diagnostic => diagnostic.Severity == "error");
        var warningCount = diagnostics.Count(diagnostic => diagnostic.Severity == "warning");
        var warningCategories = diagnostics
            .Where(diagnostic => diagnostic.Severity == "warning")
            .Select(diagnostic => diagnostic.Category)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(category => category, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var referencedObjectsValid = referenceValidation.Objects.All(reference => reference.Status is "resolved" or "external_unverified" or "local_deployment_set" or "external_temp_table_contract");
        var referencedTypesValid = referenceValidation.Types.All(reference => reference.Exists);
        var staticValidationPassed = analysis.SyntaxValid
                                     && errorCount == 0
                                     && (analysis.Module is null || analysis.HasCreateOrAlter);
        var targetComparisonState = analysis.Module is null
            ? "not_applicable"
            : targets.Any(item => item.Exists) ? "not_compared" : "target_missing";
        var deploymentAssessment = EvaluateDeploymentReadiness(staticValidationPassed, targetComparisonState);
        var readyToDeployContract = BuildReadyToDeployContract(
            staticValidationPassed,
            deploymentAssessment.DeploymentReady,
            preserveLegacyStaticSemantics: true);
        stopwatch.Stop();

        var targetResult = target is null
            ? null
            : new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["schema"] = target.Schema,
                ["name"] = target.Name,
                ["type"] = target.Type,
                ["exists"] = target.Exists,
                ["status"] = target.Exists ? "target_exists" : "target_missing",
                ["parameterCount"] = target.Parameters.Length,
                ["parameters"] = target.Parameters
            };
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["ok"] = errorCount == 0,
            ["validationMode"] = "static_parse_and_metadata_no_execute",
            ["executed"] = false,
            ["databaseWritten"] = false,
            ["source"] = sourceName,
            ["scriptLength"] = script.Length,
            ["scriptSha256"] = ComputeSha256Hex(script),
            ["syntaxValid"] = analysis.SyntaxValid,
            ["wrapper"] = new
            {
                hasCreateOrAlter = analysis.HasCreateOrAlter,
                module = analysis.Module
            },
            ["target"] = targetResult,
            ["localSyntaxValid"] = analysis.SyntaxValid,
            ["referencedObjectsValid"] = referencedObjectsValid,
            ["referencedTypesValid"] = referencedTypesValid,
            ["metadataValid"] = referencedObjectsValid && referencedTypesValid,
            ["staticValidationPassed"] = staticValidationPassed,
            ["legacyStaticReadyToDeploy"] = staticValidationPassed,
            ["deploymentReady"] = deploymentAssessment.DeploymentReady,
            ["readyToDeploy"] = readyToDeployContract.ReadyToDeploy,
            ["readyToDeploySemantics"] = readyToDeployContract.Semantics,
            ["readyToDeployDeprecated"] = readyToDeployContract.Deprecated,
            ["deploymentAssessment"] = deploymentAssessment,
            ["staticValidationState"] = errorCount > 0 ? "error" : warningCount > 0 ? "warning" : "valid",
            ["warnings"] = warningCategories,
            ["errorCount"] = errorCount,
            ["warningCount"] = warningCount,
            ["diagnosticCount"] = diagnostics.Count,
            ["diagnostics"] = diagnostics
                .OrderBy(diagnostic => diagnostic.Line ?? int.MaxValue)
                .ThenBy(diagnostic => diagnostic.Column ?? int.MaxValue)
                .ThenBy(diagnostic => diagnostic.Category, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            ["referenceSummary"] = new
            {
                objectCount = referenceValidation.Objects.Length,
                objectStatusCounts = referenceValidation.Objects
                    .GroupBy(reference => reference.Status, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase),
                typeCount = referenceValidation.Types.Length,
                missingTypeCount = referenceValidation.Types.Count(reference => !reference.Exists)
            },
            ["temporaryObjectSummary"] = new
            {
                tempTableCount = analysis.TempTables.Length,
                externalTempTableCount = analysis.ExternalTempTables.Length,
                tableVariableCount = analysis.TableVariables.Length
            },
            ["references"] = referenceValidation,
            ["tempTables"] = analysis.TempTables,
            ["externalTempTables"] = analysis.ExternalTempTables,
            ["tableVariables"] = analysis.TableVariables,
            ["elapsedMs"] = stopwatch.ElapsedMilliseconds
        };

        if (analysis.Modules.Length > 1)
        {
            result["modules"] = analysis.Modules.Select((module, index) => new
            {
                module.Target.Schema,
                module.Target.Name,
                module.Target.Type,
                module.Target.Line,
                module.Target.Column,
                targets[index].Exists,
                status = targets[index].Exists ? "target_exists" : "target_missing",
                parameterCount = targets[index].Parameters.Length,
                localParameterCount = module.Parameters.Length
            }).ToArray();
        }

        return FinalizeTsqlValidationResult(result, normalizedDetailLevel);
    }

    internal static Dictionary<string, object?> FinalizeTsqlValidationResult(
        Dictionary<string, object?> result,
        string? detailLevel)
    {
        var normalizedDetailLevel = NormalizeValidationDetailLevel(detailLevel);
        var projected = new Dictionary<string, object?>(result, StringComparer.OrdinalIgnoreCase)
        {
            ["detailLevel"] = normalizedDetailLevel,
            ["detailsIncluded"] = normalizedDetailLevel == "full"
        };
        if (normalizedDetailLevel == "full")
        {
            return projected;
        }

        projected.Remove("references");
        projected.Remove("tempTables");
        projected.Remove("externalTempTables");
        projected.Remove("tableVariables");
        if (projected.TryGetValue("target", out var targetValue)
            && targetValue is Dictionary<string, object?> target)
        {
            var targetSummary = new Dictionary<string, object?>(target, StringComparer.OrdinalIgnoreCase);
            targetSummary.Remove("parameters");
            projected["target"] = targetSummary;
        }

        return projected;
    }

    internal static string NormalizeValidationDetailLevel(string? detailLevel)
    {
        var normalized = string.IsNullOrWhiteSpace(detailLevel)
            ? "summary"
            : detailLevel.Trim().ToLowerInvariant();
        if (normalized == "detailed") return "full";
        if (normalized is not ("summary" or "full"))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Invalid validation detailLevel.",
                detailLevel,
                "Use detailLevel 'summary' or 'full'.");
        }

        return normalized;
    }

    internal static DeploymentReadiness EvaluateDeploymentReadiness(
        bool staticValidationPassed,
        string targetComparisonState)
    {
        var normalizedState = string.IsNullOrWhiteSpace(targetComparisonState)
            ? "inconclusive"
            : targetComparisonState.Trim().ToLowerInvariant();
        var targetCompared = normalizedState is "equivalent" or "definition_mismatch" or "target_missing";
        var targetDriftDetected = normalizedState == "definition_mismatch";
        var deploymentReady = staticValidationPassed
                              && normalizedState is "equivalent" or "target_missing";
        var reasonCodes = new List<string>();
        if (!staticValidationPassed)
        {
            reasonCodes.Add("STATIC_VALIDATION_FAILED");
        }

        switch (normalizedState)
        {
            case "definition_mismatch":
                reasonCodes.Add("TARGET_DRIFT_DETECTED");
                reasonCodes.Add("TARGET_LOGIC_MAY_BE_OVERWRITTEN");
                break;
            case "not_compared":
                reasonCodes.Add("TARGET_NOT_COMPARED");
                break;
            case "not_applicable":
                reasonCodes.Add("MODULE_TARGET_NOT_IDENTIFIED");
                break;
            case "inconclusive":
                reasonCodes.Add("TARGET_COMPARISON_INCONCLUSIVE");
                break;
        }

        return new DeploymentReadiness(
            normalizedState,
            targetCompared,
            targetDriftDetected,
            deploymentReady,
            deploymentReady ? "none" : targetDriftDetected ? "high" : "unknown",
            reasonCodes.ToArray());
    }

    internal static ReadyToDeployContract BuildReadyToDeployContract(
        bool staticValidationPassed,
        bool deploymentReady,
        bool preserveLegacyStaticSemantics)
    {
        return preserveLegacyStaticSemantics
            ? new ReadyToDeployContract(
                staticValidationPassed,
                "legacy_alias_of_staticValidationPassed",
                Deprecated: true)
            : new ReadyToDeployContract(
                deploymentReady,
                "conservative_alias_of_deploymentReady",
                Deprecated: false);
    }

    internal static TargetComparisonFailure? ClassifyTargetComparisonFailure(SqlMcpException exception)
    {
        return exception.ErrorCode switch
        {
            ErrorCodes.ViewDefinitionPermissionRequired =>
                new TargetComparisonFailure(
                    exception.ErrorCode,
                    exception.Message,
                    exception.Detail,
                    exception.Hint ?? "Ask an authorized database administrator to review VIEW DEFINITION for the database user.",
                    "VIEW DEFINITION"),
            ErrorCodes.ModuleDefinitionNotAvailable =>
                new TargetComparisonFailure(
                    exception.ErrorCode,
                    exception.Message,
                    exception.Detail,
                    exception.Hint ?? "The module may be encrypted or otherwise unavailable. Compare it with controlled source control or the approved deployment artifact.",
                    null),
            ErrorCodes.SqlServerPermissionRequired =>
                new TargetComparisonFailure(
                    exception.ErrorCode,
                    exception.Message,
                    exception.Detail,
                    exception.Hint ?? "Ask an authorized administrator to review the SQL Server metadata permission reported by SQL Server.",
                    InferRequiredPermission(exception.Message)),
            _ => null
        };
    }

    private static TargetComparisonFailure? ClassifyTargetComparisonFailure(SqlException exception)
    {
        if (exception.Number is not (229 or 230 or 297 or 300))
        {
            return null;
        }

        return new TargetComparisonFailure(
            ErrorCodes.SqlServerPermissionRequired,
            "SQL Server denied read-only metadata access while comparing the target module.",
            exception.Message,
            "Ask an authorized administrator to review the reported metadata permission. The MCP does not execute GRANT statements.",
            InferRequiredPermission(exception.Message));
    }

    private static string? InferRequiredPermission(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        if (message.Contains("VIEW SERVER PERFORMANCE STATE", StringComparison.OrdinalIgnoreCase))
        {
            return "VIEW SERVER PERFORMANCE STATE";
        }

        if (message.Contains("VIEW SERVER STATE", StringComparison.OrdinalIgnoreCase))
        {
            return "VIEW SERVER STATE";
        }

        return message.Contains("VIEW DEFINITION", StringComparison.OrdinalIgnoreCase)
            ? "VIEW DEFINITION"
            : null;
    }

    internal static Dictionary<string, object?> BuildInconclusiveDeploymentResult(
        object validation,
        object module,
        bool staticValidationPassed,
        TargetComparisonFailure failure)
    {
        var deploymentAssessment = EvaluateDeploymentReadiness(staticValidationPassed, "inconclusive");
        var readyToDeployContract = BuildReadyToDeployContract(
            staticValidationPassed,
            deploymentAssessment.DeploymentReady,
            preserveLegacyStaticSemantics: false);
        return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["validation"] = validation,
            ["module"] = module,
            ["targetComparison"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["state"] = deploymentAssessment.TargetComparisonState,
                ["compared"] = false,
                ["matched"] = false,
                ["errorCode"] = failure.ErrorCode,
                ["message"] = failure.Message,
                ["detail"] = failure.Detail,
                ["hint"] = failure.Hint,
                ["requiredPermission"] = failure.RequiredPermission
            },
            ["staticValidationPassed"] = staticValidationPassed,
            ["targetDriftDetected"] = false,
            ["deploymentReady"] = deploymentAssessment.DeploymentReady,
            ["readyToDeploy"] = readyToDeployContract.ReadyToDeploy,
            ["readyToDeploySemantics"] = readyToDeployContract.Semantics,
            ["readyToDeployDeprecated"] = readyToDeployContract.Deprecated,
            ["deploymentAssessment"] = deploymentAssessment,
            ["deploymentRisk"] = null,
            ["nextActions"] = new[]
            {
                "Keep deployment blocked until the target definition can be compared.",
                failure.Hint
            }
        };
    }

    private async Task<TsqlReferenceValidation> ValidateTsqlReferencesAsync(
        TsqlScriptAnalysis analysis,
        List<TsqlValidationDiagnostic> diagnostics,
        IReadOnlySet<string>? plannedModules,
        CancellationToken cancellationToken)
    {
        var localReferences = analysis.ObjectReferences
            .Where(reference => !reference.Name.StartsWith('#'))
            .Where(reference => !reference.Name.Equals("inserted", StringComparison.OrdinalIgnoreCase))
            .Where(reference => !reference.Name.Equals("deleted", StringComparison.OrdinalIgnoreCase))
            .Where(reference => !analysis.CteNames.Contains(reference.Name, StringComparer.OrdinalIgnoreCase))
            .Where(reference => !analysis.Modules.Any(module =>
                reference.Schema.Equals(module.Target.Schema, StringComparison.OrdinalIgnoreCase)
                && reference.Name.Equals(module.Target.Name, StringComparison.OrdinalIgnoreCase)))
            .Where(reference => string.IsNullOrWhiteSpace(reference.Server))
            .Where(reference => string.IsNullOrWhiteSpace(reference.Database)
                                || reference.Database.Equals(_connectionFactory.CurrentDatabase, StringComparison.OrdinalIgnoreCase))
            .GroupBy(reference => new { reference.Schema, reference.Name })
            .Select(group => group.First())
            .Take(500)
            .ToArray();
        var externalReferences = analysis.ObjectReferences
            .Where(reference => !string.IsNullOrWhiteSpace(reference.Server)
                                || (!string.IsNullOrWhiteSpace(reference.Database)
                                    && !reference.Database.Equals(_connectionFactory.CurrentDatabase, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        foreach (var reference in externalReferences)
        {
            diagnostics.Add(new TsqlValidationDiagnostic(
                "external_reference_unverified",
                "warning",
                $"External reference '{BuildObjectDisplayName(reference)}' was not resolved against the target database.",
                reference.Line,
                reference.Column,
                BuildObjectDisplayName(reference),
                "Validate the referenced database or server separately."));
        }

        var objectRows = await LoadValidationObjectsAsync(localReferences, cancellationToken);
        var objectLookup = objectRows
            .GroupBy(row => BuildTargetKey(row.Schema, row.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var objectResults = new List<TsqlObjectValidation>();
        foreach (var reference in localReferences)
        {
            var key = BuildTargetKey(reference.Schema, reference.Name);
            if (!objectLookup.TryGetValue(key, out var found))
            {
                if (plannedModules?.Contains(key) == true)
                {
                    objectResults.Add(new TsqlObjectValidation(
                        reference.Schema,
                        reference.Name,
                        reference.Kind,
                        "local_deployment_set",
                        "module",
                        []));
                    continue;
                }

                diagnostics.Add(new TsqlValidationDiagnostic(
                    "unresolved_object",
                    "error",
                    $"Referenced object '{reference.Schema}.{reference.Name}' was not found.",
                    reference.Line,
                    reference.Column,
                    $"{reference.Schema}.{reference.Name}",
                    "Use find_objects with resolve to find the intended object."));
                objectResults.Add(new TsqlObjectValidation(
                    reference.Schema,
                    reference.Name,
                    reference.Kind,
                    "unresolved",
                    null,
                    []));
                continue;
            }

            objectResults.Add(new TsqlObjectValidation(
                found.Schema,
                found.Name,
                reference.Kind,
                "resolved",
                ObjectTypeMapper.ToPublicType(found.Type),
                found.Columns.OrderBy(column => column, StringComparer.OrdinalIgnoreCase).ToArray()));
        }

        objectResults.AddRange(externalReferences.Select(reference => new TsqlObjectValidation(
            reference.Schema,
            reference.Name,
            reference.Kind,
            "external_unverified",
            null,
            [])));
        objectResults.AddRange(analysis.ExternalTempTables.Select(reference => new TsqlObjectValidation(
            string.Empty,
            reference.Name,
            "temporary_table",
            "external_temp_table_contract",
            "temporary_table_contract",
            [])));

        foreach (var column in analysis.ColumnReferences.Where(reference => reference.Identifiers.Length >= 2))
        {
            if (column.Binding is not { Kind: "database_object", Schema: not null } binding)
            {
                continue;
            }

            var key = BuildTargetKey(binding.Schema, binding.Name);
            if (!objectLookup.TryGetValue(key, out var found))
            {
                continue;
            }

            var columnName = column.Identifiers[^1];
            if (!found.Columns.Contains(columnName, StringComparer.OrdinalIgnoreCase))
            {
                diagnostics.Add(new TsqlValidationDiagnostic(
                    "unresolved_column",
                    "error",
                    $"Object '{found.Schema}.{found.Name}' has no column '{columnName}'.",
                    column.Line,
                    column.Column,
                    columnName,
                    $"Available columns: {string.Join(", ", found.Columns.OrderBy(value => value).Take(30))}"));
            }
        }

        var typeResults = await ValidateUserTypesAsync(analysis.UserTypes, diagnostics, cancellationToken);
        return new TsqlReferenceValidation(objectResults.ToArray(), typeResults);
    }

    private async Task<ValidationObject[]> LoadValidationObjectsAsync(
        IReadOnlyList<TsqlObjectReference> references,
        CancellationToken cancellationToken)
    {
        if (references.Count == 0)
        {
            return [];
        }

        var parameters = new List<SqlParameter>();
        var predicates = new List<string>();
        for (var i = 0; i < references.Count; i++)
        {
            parameters.Add(new($"@validationSchema{i}", SqlDbType.NVarChar, 128) { Value = references[i].Schema });
            parameters.Add(new($"@validationName{i}", SqlDbType.NVarChar, 128) { Value = references[i].Name });
            predicates.Add($"(S.name=@validationSchema{i} AND O.name=@validationName{i})");
        }

        var sql = $"""
                   SELECT
                       schema_name=S.name,
                       object_name=O.name,
                       object_type=O.type,
                       column_name=C.name
                   FROM sys.all_objects O
                   INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                   LEFT JOIN sys.all_columns C ON C.object_id=O.object_id
                   WHERE ({string.Join(" OR ", predicates)})
                   ORDER BY S.name, O.name, C.column_id;
                   """;
        var rows = await QueryAsync(
            sql,
            parameters,
            reader => new
            {
                Schema = reader.GetString("schema_name"),
                Name = reader.GetString("object_name"),
                Type = reader.GetString("object_type").Trim(),
                Column = reader.GetNullableString("column_name")
            },
            cancellationToken);
        return rows
            .GroupBy(row => BuildTargetKey(row.Schema, row.Name), StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var first = group.First();
                return new ValidationObject(
                    first.Schema,
                    first.Name,
                    first.Type,
                    group.Select(row => row.Column)
                        .Where(column => !string.IsNullOrWhiteSpace(column))
                        .Select(column => column!)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase));
            })
            .ToArray();
    }

    private async Task<TsqlTypeValidation[]> ValidateUserTypesAsync(
        IReadOnlyList<TsqlUserTypeReference> userTypes,
        List<TsqlValidationDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var uniqueTypes = userTypes
            .GroupBy(type => new { type.Schema, type.Name })
            .Select(group => group.First())
            .Take(200)
            .ToArray();
        if (uniqueTypes.Length == 0)
        {
            return [];
        }

        var parameters = new List<SqlParameter>();
        var predicates = new List<string>();
        for (var i = 0; i < uniqueTypes.Length; i++)
        {
            parameters.Add(new($"@typeSchema{i}", SqlDbType.NVarChar, 128) { Value = uniqueTypes[i].Schema });
            parameters.Add(new($"@typeName{i}", SqlDbType.NVarChar, 128) { Value = uniqueTypes[i].Name });
            predicates.Add($"(S.name=@typeSchema{i} AND T.name=@typeName{i})");
        }

        var sql = $"""
                   SELECT schema_name=S.name, type_name=T.name, is_table_type=T.is_table_type
                   FROM sys.types T
                   INNER JOIN sys.schemas S ON S.schema_id=T.schema_id
                   WHERE {string.Join(" OR ", predicates)};
                   """;
        var rows = await QueryAsync(
            sql,
            parameters,
            reader => new
            {
                Schema = reader.GetString("schema_name"),
                Name = reader.GetString("type_name"),
                IsTableType = reader.GetBoolean("is_table_type")
            },
            cancellationToken);
        var lookup = rows.ToDictionary(
            row => BuildTargetKey(row.Schema, row.Name),
            StringComparer.OrdinalIgnoreCase);
        return uniqueTypes.Select(type =>
        {
            var exists = lookup.TryGetValue(BuildTargetKey(type.Schema, type.Name), out var row);
            if (!exists)
            {
                diagnostics.Add(new TsqlValidationDiagnostic(
                    "unresolved_type",
                    "error",
                    $"User-defined type '{type.Schema}.{type.Name}' was not found.",
                    type.Line,
                    type.Column,
                    $"{type.Schema}.{type.Name}",
                    "Create the type first or correct the parameter/column type."));
            }

            return new TsqlTypeValidation(
                type.Schema,
                type.Name,
                exists,
                row?.IsTableType);
        }).ToArray();
    }

    private async Task<ValidationTarget> GetValidationTargetAsync(
        TsqlModuleTarget module,
        CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               object_type=O.type,
                               parameter_name=P.name,
                               type_schema=TS.name,
                               type_name=T.name
                           FROM sys.objects O
                           INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                           LEFT JOIN sys.parameters P ON P.object_id=O.object_id AND P.parameter_id>0
                           LEFT JOIN sys.types T ON T.user_type_id=P.user_type_id
                           LEFT JOIN sys.schemas TS ON TS.schema_id=T.schema_id
                           WHERE S.name=@schema AND O.name=@name
                           ORDER BY P.parameter_id;
                           """;
        var rows = await QueryAsync(
            sql,
            [
                new("@schema", SqlDbType.NVarChar, 128) { Value = module.Schema },
                new("@name", SqlDbType.NVarChar, 128) { Value = module.Name }
            ],
            reader => new
            {
                Type = reader.GetString("object_type").Trim(),
                ParameterName = reader.GetNullableString("parameter_name"),
                TypeSchema = reader.GetNullableString("type_schema"),
                TypeName = reader.GetNullableString("type_name")
            },
            cancellationToken);
        return new ValidationTarget(
            module.Schema,
            module.Name,
            module.Type,
            rows.Count > 0,
            rows
                .Where(row => !string.IsNullOrWhiteSpace(row.ParameterName))
                .Select(row => new ValidationParameter(
                    row.ParameterName!,
                    string.IsNullOrWhiteSpace(row.TypeSchema)
                    || row.TypeSchema.Equals("sys", StringComparison.OrdinalIgnoreCase)
                        ? row.TypeName ?? string.Empty
                        : $"{row.TypeSchema}.{row.TypeName}"))
                .ToArray());
    }

    private static void AddTargetParameterContractDiagnostics(
        IReadOnlyList<TsqlParameterDefinition> localParameters,
        IReadOnlyList<ValidationParameter> targetParameters,
        List<TsqlValidationDiagnostic> diagnostics,
        TsqlModuleTarget? module)
    {
        var localLookup = localParameters
            .GroupBy(parameter => parameter.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var targetLookup = targetParameters
            .GroupBy(parameter => parameter.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var local in localLookup.Values)
        {
            if (!targetLookup.TryGetValue(local.Name, out var target))
            {
                diagnostics.Add(new TsqlValidationDiagnostic(
                    "type_warning",
                    "warning",
                    $"Parameter '{local.Name}' is new relative to the current target module.",
                    local.Line,
                    local.Column,
                    local.Name,
                    "Confirm callers will supply the new parameter or that it has a default."));
                continue;
            }

            if (!NormalizeTypeName(local.DataType).Equals(
                    NormalizeTypeName(target.DataType),
                    StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(new TsqlValidationDiagnostic(
                    "type_warning",
                    "warning",
                    $"Parameter '{local.Name}' changes type from '{target.DataType}' to '{local.DataType}'.",
                    local.Line,
                    local.Column,
                    local.Name,
                    "Review caller compatibility and implicit conversions."));
            }
        }

        foreach (var target in targetLookup.Values.Where(target => !localLookup.ContainsKey(target.Name)))
        {
            diagnostics.Add(new TsqlValidationDiagnostic(
                "type_warning",
                "warning",
                module is null
                    ? $"Target parameter '{target.Name}' is removed by the local script."
                    : $"Target parameter '{target.Name}' is removed by the local script for '{module.Schema}.{module.Name}'.",
                module?.Line,
                module?.Column,
                target.Name,
                "Review existing callers before deployment."));
        }
    }

    private static string NormalizeTypeName(string typeName)
    {
        return typeName.Replace("[", string.Empty, StringComparison.Ordinal)
            .Replace("]", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);
    }

    private static string BuildObjectDisplayName(TsqlObjectReference reference)
    {
        return string.Join(
            ".",
            new[] { reference.Server, reference.Database, reference.Schema, reference.Name }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    public async Task<object> CompareTableToFileAsync(
        string schema,
        string name,
        string filePath,
        bool includeDetails,
        bool includeDescriptions,
        int? maxTotalTokens,
        string[]? fields,
        CancellationToken cancellationToken)
    {
        var file = GetReadableCompareFile(filePath);
        var script = (await SqlFileTextDecoder.ReadSqlFileAsync(file.FullName, cancellationToken, MaxCompareFileBytes)).Text;
        var analysis = TableScriptAnalyzer.Analyze(script, schema, name);
        var staticValidationState = analysis.Diagnostics.Any(diagnostic => diagnostic.Severity == "error")
            ? "error"
            : analysis.Diagnostics.Any(diagnostic => diagnostic.Severity == "warning") ? "warning" : "valid";
        var warnings = analysis.Diagnostics
            .Where(diagnostic => diagnostic.Severity == "warning")
            .Select(diagnostic => diagnostic.Category)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(category => category, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (analysis.Table is null)
        {
            var invalid = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["schema"] = schema,
                ["name"] = name,
                ["filePath"] = file.FullName,
                ["status"] = "local_invalid",
                ["deploymentState"] = "inconclusive",
                ["equivalent"] = false,
                ["staticValidationState"] = staticValidationState,
                ["warnings"] = warnings,
                ["descriptionsCompared"] = includeDescriptions,
                ["differenceCount"] = 0,
                ["differenceSummary"] = new Dictionary<string, int>(),
                ["diagnosticCount"] = analysis.Diagnostics.Length
            };
            if (includeDetails)
            {
                invalid["analysis"] = analysis;
            }

            return FinalizeTableComparisonResult(invalid, includeDetails, fields, maxTotalTokens);
        }

        try
        {
            var actual = await LoadTableSchemaModelAsync(schema, name, cancellationToken);
            var comparison = TableScriptAnalyzer.Compare(analysis.Table, actual, includeDescriptions);
            var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["schema"] = actual.Schema,
                ["name"] = actual.Name,
                ["filePath"] = file.FullName,
                ["status"] = comparison.Equivalent ? "equivalent" : "definition_mismatch",
                ["deploymentState"] = comparison.Equivalent ? "equivalent" : "definition_mismatch",
                ["equivalent"] = comparison.Equivalent,
                ["staticValidationState"] = staticValidationState,
                ["warnings"] = warnings,
                ["descriptionsCompared"] = includeDescriptions,
                ["differenceCount"] = comparison.Differences.Length,
                ["differenceSummary"] = comparison.Differences
                    .GroupBy(difference => difference.Section, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase),
                ["diagnosticCount"] = analysis.Diagnostics.Length
            };
            if (includeDetails)
            {
                result["local"] = analysis.Table;
                result["target"] = actual;
                result["differences"] = comparison.Differences;
                result["diagnostics"] = analysis.Diagnostics;
            }

            return FinalizeTableComparisonResult(result, includeDetails, fields, maxTotalTokens);
        }
        catch (SqlMcpException ex) when (ex.ErrorCode == ErrorCodes.ObjectNotFound)
        {
            var missing = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["schema"] = schema,
                ["name"] = name,
                ["filePath"] = file.FullName,
                ["status"] = "target_missing",
                ["deploymentState"] = "not_deployed",
                ["equivalent"] = false,
                ["staticValidationState"] = staticValidationState,
                ["warnings"] = warnings,
                ["descriptionsCompared"] = includeDescriptions,
                ["differenceCount"] = 0,
                ["differenceSummary"] = new Dictionary<string, int>(),
                ["diagnosticCount"] = analysis.Diagnostics.Length
            };
            if (includeDetails)
            {
                missing["local"] = analysis.Table;
                missing["diagnostics"] = analysis.Diagnostics;
            }

            return FinalizeTableComparisonResult(missing, includeDetails, fields, maxTotalTokens);
        }
    }

    public async Task<object> CompareModuleToFileAsync(
        string schema,
        string name,
        string filePath,
        int? contextLines,
        string? diffMode,
        int? maxHunks,
        int? maxDiffLinesPerSide,
        CancellationToken cancellationToken)
    {
        var module = await GetModuleDefinitionCoreAsync(schema, name, cancellationToken);
        var file = GetReadableCompareFile(filePath);
        var diffOptions = BuildDiffOutputOptions(contextLines, diffMode, maxHunks, maxDiffLinesPerSide);
        return await BuildModuleFileComparisonAsync(module, file, diffOptions, cancellationToken);
    }

    public async Task<object> CompareModuleToRepoAsync(
        string schema,
        string name,
        string? root,
        string[]? patterns,
        string[]? excludePatterns,
        int? maxCandidates,
        int? contextLines,
        string? diffMode,
        int? maxHunks,
        int? maxDiffLinesPerSide,
        CancellationToken cancellationToken)
    {
        var module = await GetModuleDefinitionCoreAsync(schema, name, cancellationToken);
        var effectiveExcludePatterns = MergeRepoCompareExcludePatterns(_options.Compare.RepoExcludePatterns, excludePatterns);
        var discovery = FindModuleSqlFileDiscovery(root, module.Schema, module.Name, patterns, effectiveExcludePatterns, maxCandidates);
        if (discovery.SelectedCandidate is null)
        {
            return new
            {
                schema = module.Schema,
                name = module.Name,
                type = module.Type,
                typeDesc = module.TypeDesc,
                status = discovery.Ambiguous ? "ambiguous" : "no_candidate",
                compared = false,
                candidateCount = discovery.CandidateCount,
                discovery,
                nextActions = new[]
                {
                    "Pass filePath to compare_local_to_db when you know the exact SQL file.",
                    "Pass root or patterns to compare_local_to_db to narrow repository file discovery."
                }
            };
        }

        var selectedFile = GetReadableCompareFile(discovery.SelectedCandidate.Path);
        var diffOptions = BuildDiffOutputOptions(contextLines, diffMode, maxHunks, maxDiffLinesPerSide);
        var comparison = await BuildModuleFileComparisonAsync(module, selectedFile, diffOptions, cancellationToken);

        return new
        {
            schema = module.Schema,
            name = module.Name,
            type = module.Type,
            typeDesc = module.TypeDesc,
            status = "compared",
            compared = true,
            candidateCount = discovery.CandidateCount,
            discovery,
            selectedFile = discovery.SelectedCandidate,
            comparison.Summary,
            comparison,
            exactMatch = comparison.ExactMatch,
            normalizedMatch = comparison.NormalizedMatch,
            sqlNormalizedMatch = comparison.SqlNormalizedMatch,
            bodyMatch = comparison.BodyMatch,
            semanticMatch = comparison.SemanticMatch,
            differenceKind = comparison.DifferenceKind,
            targetDriftDetected = comparison.DifferenceKind == "body_changed",
            deploymentRisk = comparison.DeploymentRisk,
            firstBodyDifference = comparison.FirstBodyDifference,
            changedLineSummary = comparison.ChangedLineSummary,
            nextActions = comparison.NextActions
        };
    }

    public async Task<object> CompareModulesToFilesAsync(
        DeploymentModuleInput[] modules,
        string? diffMode,
        bool onlyMismatches,
        bool? includeDiff,
        int? maxTotalTokens,
        string[]? fields,
        CancellationToken cancellationToken)
    {
        if (modules is null || modules.Length == 0)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "modules is required.");
        }

        if (modules.Length > 100)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Deployment set is too large.",
                $"count={modules.Length}",
                "Pass at most 100 modules.");
        }

        var diffOptions = BuildDiffOutputOptions(
            contextLines: 3,
            diffMode: string.IsNullOrWhiteSpace(diffMode) ? "summary" : diffMode,
            maxHunks: null,
            maxDiffLinesPerSide: null);
        var effectiveIncludeDiff = includeDiff ?? !diffOptions.Mode.Equals("summary", StringComparison.OrdinalIgnoreCase);
        var plannedModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in modules)
        {
            if (module is null || string.IsNullOrWhiteSpace(module.Name))
            {
                continue;
            }

            try
            {
                var (_, resolvedPlanSchema, resolvedPlanName) = _options.ResolveQualifiedObject(
                    _connectionFactory.CurrentDatabase,
                    module.Schema,
                    module.Name);
                plannedModules.Add(BuildTargetKey(resolvedPlanSchema, resolvedPlanName));
            }
            catch (SqlMcpException)
            {
                if (!string.IsNullOrWhiteSpace(module.Schema))
                {
                    plannedModules.Add(BuildTargetKey(module.Schema, module.Name));
                }
            }
        }

        var items = new List<Dictionary<string, object?>>();
        for (var i = 0; i < modules.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var moduleInput = modules[i];
            if (moduleInput is null
                || string.IsNullOrWhiteSpace(moduleInput.Schema)
                || string.IsNullOrWhiteSpace(moduleInput.Name)
                || string.IsNullOrWhiteSpace(moduleInput.FilePath))
            {
                items.Add(new Dictionary<string, object?>
                {
                    ["deploymentOrder"] = i + 1,
                    ["schema"] = moduleInput?.Schema,
                    ["name"] = moduleInput?.Name,
                    ["filePath"] = moduleInput?.FilePath,
                    ["status"] = "local_invalid",
                    ["deploymentState"] = "inconclusive",
                    ["matched"] = false,
                    ["staticValidationState"] = "error",
                    ["warnings"] = Array.Empty<string>(),
                    ["errorCode"] = ErrorCodes.ConfigInvalid,
                    ["error"] = "schema, name, and filePath are required."
                });
                continue;
            }

            string moduleDatabase = _connectionFactory.CurrentDatabase;
            string moduleSchema = moduleInput.Schema;
            string moduleName = moduleInput.Name;
            FileInfo file;
            try
            {
                (moduleDatabase, moduleSchema, moduleName) = _options.ResolveQualifiedObject(
                    _connectionFactory.CurrentDatabase,
                    moduleInput.Schema,
                    moduleInput.Name);
                file = GetReadableCompareFile(moduleInput.FilePath);
            }
            catch (SqlMcpException ex)
            {
                var localMissing = ex.ErrorCode == ErrorCodes.LocalMissing;
                items.Add(new Dictionary<string, object?>
                {
                    ["deploymentOrder"] = i + 1,
                    ["database"] = moduleDatabase,
                    ["schema"] = moduleSchema,
                    ["name"] = moduleName,
                    ["filePath"] = moduleInput.FilePath,
                    ["status"] = localMissing ? "local_missing" : "local_invalid",
                    ["deploymentState"] = "inconclusive",
                    ["matched"] = false,
                    ["staticValidationState"] = "error",
                    ["warnings"] = Array.Empty<string>(),
                    ["errorCode"] = ex.ErrorCode,
                    ["error"] = ex.Message
                });
                continue;
            }

            var script = (await SqlFileTextDecoder.ReadSqlFileAsync(file.FullName, cancellationToken, MaxCompareFileBytes)).Text;
            var validationObject = await ValidateTsqlScriptCoreAsync(
                script,
                file.FullName,
                plannedModules,
                detailLevel: "summary",
                cancellationToken);
            var validation = JsonSerializer.SerializeToElement(validationObject, JsonResponse.Options);
            var localSyntaxValid = validation.GetProperty("localSyntaxValid").GetBoolean();
            var referencedObjectsValid = validation.GetProperty("referencedObjectsValid").GetBoolean();
            var staticValidationPassed = validation.GetProperty("staticValidationPassed").GetBoolean();
            var staticValidationState = validation.GetProperty("staticValidationState").GetString() ?? "valid";
            var warnings = validation.GetProperty("warnings").EnumerateArray()
                .Select(value => value.GetString())
                .OfType<string>()
                .ToArray();
            try
            {
                var databaseModule = await GetModuleDefinitionCoreAsync(
                    moduleSchema,
                    moduleName,
                    cancellationToken);
                var comparison = await BuildModuleFileComparisonAsync(
                    databaseModule,
                    file,
                    diffOptions,
                    cancellationToken);
                var matched = comparison.DifferenceKind is "exact_match" or "wrapper_only" or "format_only" or "comment_only";
                var deploymentAssessment = EvaluateDeploymentReadiness(
                    staticValidationPassed,
                    matched ? "equivalent" : "definition_mismatch");
                var readyToDeployContract = BuildReadyToDeployContract(
                    staticValidationPassed,
                    deploymentAssessment.DeploymentReady,
                    preserveLegacyStaticSemantics: true);
                var item = new Dictionary<string, object?>
                {
                    ["deploymentOrder"] = i + 1,
                    ["database"] = moduleDatabase,
                    ["schema"] = databaseModule.Schema,
                    ["name"] = databaseModule.Name,
                    ["filePath"] = file.FullName,
                    ["status"] = comparison.DifferenceKind,
                    ["deploymentState"] = matched ? "equivalent" : "definition_mismatch",
                    ["matched"] = matched,
                    ["localSyntaxValid"] = localSyntaxValid,
                    ["referencedObjectsValid"] = referencedObjectsValid,
                    ["staticValidationPassed"] = staticValidationPassed,
                    ["deploymentReady"] = deploymentAssessment.DeploymentReady,
                    ["readyToDeploy"] = readyToDeployContract.ReadyToDeploy,
                    ["readyToDeploySemantics"] = readyToDeployContract.Semantics,
                    ["readyToDeployDeprecated"] = readyToDeployContract.Deprecated,
                    ["targetDriftDetected"] = deploymentAssessment.TargetDriftDetected,
                    ["deploymentRisk"] = comparison.DeploymentRisk,
                    ["staticValidationState"] = staticValidationState,
                    ["warnings"] = warnings,
                    ["summary"] = comparison.Summary
                };
                if (effectiveIncludeDiff)
                {
                    item["comparison"] = comparison;
                    item["diff"] = comparison.Diff;
                }

                items.Add(item);
            }
            catch (SqlMcpException ex) when (ex.ErrorCode == ErrorCodes.ObjectNotFound)
            {
                var deploymentAssessment = EvaluateDeploymentReadiness(staticValidationPassed, "target_missing");
                var readyToDeployContract = BuildReadyToDeployContract(
                    staticValidationPassed,
                    deploymentAssessment.DeploymentReady,
                    preserveLegacyStaticSemantics: true);
                var item = new Dictionary<string, object?>
                {
                    ["deploymentOrder"] = i + 1,
                    ["database"] = moduleDatabase,
                    ["schema"] = moduleSchema,
                    ["name"] = moduleName,
                    ["filePath"] = file.FullName,
                    ["status"] = "target_missing",
                    ["deploymentState"] = "not_deployed",
                    ["matched"] = false,
                    ["localSyntaxValid"] = localSyntaxValid,
                    ["referencedObjectsValid"] = referencedObjectsValid,
                    ["staticValidationPassed"] = staticValidationPassed,
                    ["deploymentReady"] = deploymentAssessment.DeploymentReady,
                    ["readyToDeploy"] = readyToDeployContract.ReadyToDeploy,
                    ["readyToDeploySemantics"] = readyToDeployContract.Semantics,
                    ["readyToDeployDeprecated"] = readyToDeployContract.Deprecated,
                    ["targetDriftDetected"] = false,
                    ["staticValidationState"] = staticValidationState,
                    ["warnings"] = warnings
                };
                if (effectiveIncludeDiff)
                {
                    item["validation"] = validationObject;
                }

                items.Add(item);
            }
            catch (SqlMcpException ex)
            {
                var readyToDeployContract = BuildReadyToDeployContract(
                    staticValidationPassed,
                    deploymentReady: false,
                    preserveLegacyStaticSemantics: true);
                var failedItem = new Dictionary<string, object?>
                {
                    ["deploymentOrder"] = i + 1,
                    ["schema"] = moduleInput.Schema,
                    ["name"] = moduleInput.Name,
                    ["filePath"] = file.FullName,
                    ["status"] = "error",
                    ["deploymentState"] = "inconclusive",
                    ["matched"] = false,
                    ["localSyntaxValid"] = localSyntaxValid,
                    ["referencedObjectsValid"] = referencedObjectsValid,
                    ["staticValidationPassed"] = staticValidationPassed,
                    ["deploymentReady"] = false,
                    ["readyToDeploy"] = readyToDeployContract.ReadyToDeploy,
                    ["readyToDeploySemantics"] = readyToDeployContract.Semantics,
                    ["readyToDeployDeprecated"] = readyToDeployContract.Deprecated,
                    ["targetDriftDetected"] = false,
                    ["staticValidationState"] = "error",
                    ["warnings"] = warnings,
                    ["errorCode"] = ex.ErrorCode,
                    ["error"] = ex.Message
                };
                AddConnectionDiagnostic(failedItem, ex);
                items.Add(failedItem);
            }
        }

        var statusCounts = items
            .Select(item => item["status"]?.ToString() ?? "unknown")
            .GroupBy(status => status, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var selectedItems = onlyMismatches
            ? items.Where(item => !string.Equals(item["deploymentState"]?.ToString(), "equivalent", StringComparison.OrdinalIgnoreCase)).ToList()
            : items;
        var projected = ProjectDeploymentItems(selectedItems, fields);
        var budgeted = ApplyDeploymentTokenBudget(projected, maxTotalTokens);
        return new
        {
            count = items.Count,
            returnedCount = budgeted.Items.Count,
            filteredCount = items.Count - selectedItems.Count,
            omittedCount = selectedItems.Count - budgeted.Items.Count,
            deploymentOrderPreserved = true,
            diffMode = diffOptions.Mode,
            onlyMismatches,
            includeDiff = effectiveIncludeDiff,
            maxTotalTokens = NormalizeDeploymentTokenBudget(maxTotalTokens),
            statusCounts,
            deploymentState = AggregateDeploymentState(items.Select(item => item["deploymentState"]?.ToString() ?? "inconclusive")),
            truncated = budgeted.Truncated,
            truncationReason = budgeted.Truncated ? "maxTotalTokens" : null,
            items = budgeted.Items
        };
    }

    public async Task<object> VerifyDeploymentSetAsync(
        DeploymentTableInput[]? tables,
        DeploymentModuleInput[]? modules,
        DeploymentConfigPatchInput[]? configPatches,
        bool onlyMismatches,
        bool includeDiff,
        int? maxTotalTokens,
        string[]? fields,
        CancellationToken cancellationToken)
    {
        tables ??= [];
        modules ??= [];
        configPatches ??= [];
        var requestedCount = tables.Length + modules.Length + configPatches.Length;
        if (requestedCount == 0)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "At least one table, module, or config patch is required.");
        }

        if (requestedCount > 100)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Deployment set is too large.",
                $"count={requestedCount}",
                "Pass at most 100 combined deployment items.");
        }

        PreflightDeploymentTargets(tables, modules);
        var items = new List<Dictionary<string, object?>>();
        foreach (var table in tables)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (table is null)
            {
                items.Add(BuildDeploymentErrorItem(
                    "table",
                    "dbo",
                    string.Empty,
                    null,
                    new SqlMcpException(ErrorCodes.ConfigInvalid, "Table deployment item cannot be null.")));
                continue;
            }

            object result;
            string tableDatabase = _connectionFactory.CurrentDatabase;
            string tableSchema = table.Schema;
            string tableName = table.Name;
            try
            {
                (tableDatabase, tableSchema, tableName) = _options.ResolveQualifiedObject(
                    _connectionFactory.CurrentDatabase,
                    table.Schema,
                    table.Name);
                result = await CompareTableToFileAsync(
                    tableSchema,
                    tableName,
                    table.FilePath,
                    includeDetails: includeDiff,
                    includeDescriptions: table.IncludeDescriptions,
                    maxTotalTokens: 50_000,
                    fields: null,
                    cancellationToken);
            }
            catch (SqlMcpException ex)
            {
                items.Add(BuildDeploymentErrorItem("table", tableSchema, tableName, table.FilePath, ex));
                continue;
            }

            var element = JsonSerializer.SerializeToElement(result, JsonResponse.Options);
            var item = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["kind"] = "table",
                ["database"] = tableDatabase,
                ["schema"] = tableSchema,
                ["name"] = tableName,
                ["filePath"] = table.FilePath,
                ["status"] = GetJsonString(element, "status") ?? "inconclusive",
                ["deploymentState"] = GetJsonString(element, "deploymentState") ?? "inconclusive",
                ["staticValidationState"] = GetJsonString(element, "staticValidationState") ?? "valid",
                ["warnings"] = GetJsonProperty(element, "warnings"),
                ["summary"] = GetJsonString(element, "deploymentState") == "equivalent"
                    ? "Target table structure is equivalent to the deployment script."
                    : "Target table structure differs from the deployment script or could not be verified."
            };
            if (includeDiff)
            {
                item["details"] = element;
                item["diff"] = GetJsonProperty(element, "differences");
            }

            items.Add(item);
        }

        if (modules.Length > 0)
        {
            var moduleResult = await CompareModulesToFilesAsync(
                modules,
                includeDiff ? "compact" : "summary",
                onlyMismatches: false,
                includeDiff,
                maxTotalTokens: 50_000,
                fields: null,
                cancellationToken);
            var moduleElement = JsonSerializer.SerializeToElement(moduleResult, JsonResponse.Options);
            foreach (var moduleItem in moduleElement.GetProperty("items").EnumerateArray())
            {
                var item = moduleItem.EnumerateObject()
                    .ToDictionary(property => property.Name, property => (object?)property.Value.Clone(), StringComparer.OrdinalIgnoreCase);
                item["kind"] = "module";
                items.Add(item);
            }
        }

        foreach (var configPatch in configPatches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (configPatch is null)
            {
                items.Add(BuildDeploymentErrorItem(
                    "config_patch",
                    null,
                    string.Empty,
                    null,
                    new SqlMcpException(ErrorCodes.ConfigInvalid, "Configuration patch item cannot be null.")));
                continue;
            }

            object result;
            string patchDatabase = _connectionFactory.CurrentDatabase;
            try
            {
                result = await VerifyConfigPatchFileAsync(
                    configPatch.FilePath,
                    configPatch.Profile,
                    includeValues: includeDiff,
                    cancellationToken);
            }
            catch (SqlMcpException ex)
            {
                items.Add(BuildDeploymentErrorItem(
                    "config_patch",
                    null,
                    Path.GetFileName(configPatch.FilePath),
                    configPatch.FilePath,
                    ex));
                continue;
            }

            var element = JsonSerializer.SerializeToElement(result, JsonResponse.Options);
            var state = GetJsonString(element, "deploymentState") ?? "inconclusive";
            var item = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["kind"] = "config_patch",
                ["database"] = patchDatabase,
                ["schema"] = null,
                ["name"] = Path.GetFileName(configPatch.FilePath),
                ["filePath"] = configPatch.FilePath,
                ["profile"] = configPatch.Profile,
                ["status"] = state,
                ["deploymentState"] = state,
                ["staticValidationState"] = GetJsonProperty(element, "syntaxValid") is JsonElement syntax && syntax.ValueKind == JsonValueKind.True
                    ? "valid"
                    : "warning",
                ["warnings"] = GetJsonProperty(element, "diagnostics"),
                ["summary"] = $"Configuration patch state is {state}."
            };
            if (includeDiff)
            {
                item["details"] = element;
            }

            items.Add(item);
        }

        var stateCounts = items.Select(item => item.GetValueOrDefault("deploymentState")?.ToString() ?? "inconclusive")
            .GroupBy(state => state, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var deploymentState = AggregateDeploymentState(items.Select(item => item.GetValueOrDefault("deploymentState")?.ToString() ?? "inconclusive"));
        var selected = onlyMismatches
            ? items.Where(item => item.GetValueOrDefault("deploymentState")?.ToString() is not ("deployed" or "equivalent")).ToList()
            : items;
        var projected = ProjectDeploymentItems(selected, fields);
        var budgeted = ApplyDeploymentTokenBudget(projected, maxTotalTokens);
        return new
        {
            deploymentState,
            count = items.Count,
            returnedCount = budgeted.Items.Count,
            filteredCount = items.Count - selected.Count,
            omittedCount = selected.Count - budgeted.Items.Count,
            onlyMismatches,
            includeDiff,
            maxTotalTokens = NormalizeDeploymentTokenBudget(maxTotalTokens),
            stateCounts,
            truncated = budgeted.Truncated,
            truncationReason = budgeted.Truncated ? "maxTotalTokens" : null,
            items = budgeted.Items
        };
    }

    public async Task<object> AnalyzeModuleTempTablesAsync(
        string schema,
        string name,
        CancellationToken cancellationToken)
    {
        var module = await GetModuleDefinitionCoreAsync(schema, name, cancellationToken);
        var analysis = AnalyzeTempTables(module.Definition);

        return new
        {
            schema = module.Schema,
            name = module.Name,
            type = module.Type,
            typeDesc = module.TypeDesc,
            module.ModifyDate,
            lineCount = SplitDefinitionLines(module.Definition).Length,
            tempTableCount = analysis.TempTables.Length,
            analysis.TempTables
        };
    }

    public async Task<object> GetDependenciesAsync(
        string schema,
        string name,
        string? direction,
        CancellationToken cancellationToken,
        bool includeTextMatches = true)
    {
        var dbObject = await GetObjectAsync(
            schema,
            name,
            ["U", "V", "P", "PC", "FN", "IF", "TF", "FS", "FT", "TR"],
            cancellationToken);

        var normalizedDirection = string.IsNullOrWhiteSpace(direction)
            ? "both"
            : direction.Trim().ToLowerInvariant();

        if (normalizedDirection is not ("incoming" or "outgoing" or "both"))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "direction must be incoming, outgoing, or both.");
        }

        var reads = StartDependencyReads(dbObject, normalizedDirection, includeTextMatches, cancellationToken);
        return await reads.CompleteAsync(dbObject);
    }

    private DependencyReads StartDependencyReads(
        DbObjectInfo dbObject, string normalizedDirection, bool includeTextMatches, CancellationToken cancellationToken)
    {
        // Defer the potentially expensive text search for catalog-only calls.
        var outgoing = normalizedDirection is "outgoing" or "both"
            ? GetOutgoingDependenciesAsync(dbObject.ObjectId, cancellationToken) : null;
        var incoming = normalizedDirection is "incoming" or "both"
            ? GetIncomingDependenciesAsync(dbObject.ObjectId, cancellationToken) : null;
        var matches = incoming != null && includeTextMatches
            ? GetIncomingTextMatchesAsync(dbObject.Name, dbObject.ObjectId, 30, cancellationToken) : null;
        return new(outgoing, incoming, matches);
    }

    internal sealed record DependencyReads(Task<object[]>? Outgoing, Task<object[]>? Incoming, Task<object[]>? Matches)
    {
        internal IEnumerable<Task<object[]>> Tasks => new[] { Outgoing, Incoming, Matches }.OfType<Task<object[]>>();

        internal async Task<object> CompleteAsync(DbObjectInfo dbObject)
        {
            try
            {
                await Task.WhenAll(Tasks);
            }
            catch (SqlMcpException ex) when (ex.ErrorCode == ErrorCodes.SqlServerPermissionRequired
                && ex.SqlErrorNumber == 229 && ex.Hint is null)
            {
                var hint = "Dependency lookup denied. Check access to sys.sql_expression_dependencies. " +
                    "Missing results do not mean there are no dependencies.";
                if (Outgoing is not null && dbObject.Type is "P" or "V" or "FN" or "IF" or "TF" or "TR")
                    hint += " For readable SQL modules, get_module_definition with outline=true shows static " +
                        "outgoing references only. These are not confirmed catalog dependencies.";
                throw new SqlMcpException(ex.ErrorCode, ex.Message, ex.Detail, hint, ex, ex.SqlErrorNumber,
                    ex.LineNumber, ex.Suggestions, ex.ErrorDetails);
            }
            return ToResult(dbObject);
        }

        internal object ToResult(DbObjectInfo dbObject) => new
        {
            schema = dbObject.Schema, name = dbObject.Name, type = ObjectTypeMapper.ToPublicType(dbObject.Type),
            outgoing = Outgoing?.Result, incoming = Incoming?.Result, textMatches = Matches?.Result,
            textSearchIncluded = Matches != null
        };
    }

    public async Task<object> GetCallersAsync(
        string schema,
        string name,
        string[]? objectTypes,
        int? limit,
        CancellationToken cancellationToken)
    {
        var target = await GetObjectAsync(
            schema,
            name,
            ["U", "V", "P", "PC", "FN", "IF", "TF", "FS", "FT", "TR"],
            cancellationToken);
        var effectiveLimit = _options.Limits.ClampRows(limit);
        var allowedTypes = ObjectTypeMapper.MapModuleTypes(objectTypes).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dependencyTask = LoadDependencyEdgesForObjectAsync(target.ObjectId, incoming: true, cancellationToken);
        var staticMatchesTask = FindUsageModuleMatchesAsync(
            target.Name,
            target.Schema,
            objectTypes,
            "ranked",
            cancellationToken);
        await Task.WhenAll(dependencyTask, staticMatchesTask);
        var dependencyEdges = dependencyTask.Result;
        var confirmed = dependencyEdges
            .Where(edge => edge.ToObjectId == target.ObjectId && allowedTypes.Contains(edge.FromType))
            .OrderBy(edge => edge.FromSchema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(edge => edge.FromName, StringComparer.OrdinalIgnoreCase)
            .Take(effectiveLimit)
            .ToArray();
        var transactionSignals = await LoadModuleTransactionSignalsAsync(
            confirmed.Select(edge => edge.FromObjectId).Distinct().ToArray(),
            cancellationToken);
        var staticMatches = staticMatchesTask.Result;
        var staticPage = staticMatches
            .Where(match => !match.Schema.Equals(target.Schema, StringComparison.OrdinalIgnoreCase)
                            || !match.ObjectName.Equals(target.Name, StringComparison.OrdinalIgnoreCase))
            .Where(match => match.MatchKind is not "text_contains")
            .Take(effectiveLimit)
            .ToArray();

        return new
        {
            target = new
            {
                target.Schema,
                target.Name,
                type = ObjectTypeMapper.ToPublicType(target.Type)
            },
            confirmedCallers = confirmed.Select(edge => new
            {
                schema = edge.FromSchema,
                name = edge.FromName,
                type = ObjectTypeMapper.ToPublicType(edge.FromType),
                source = "sys.sql_expression_dependencies",
                confidence = 1.0,
                lineNumber = (int?)null,
                columnNumber = (int?)null,
                context = "Confirmed dependency; SQL Server metadata does not retain source line.",
                transactionSignals = transactionSignals.GetValueOrDefault(edge.FromObjectId, [])
            }).ToArray(),
            staticCallSites = staticPage,
            dynamicSqlCallSites = staticPage
                .Where(match => match.MatchKind == "dynamic_sql_string")
                .ToArray(),
            notFound = confirmed.Length == 0 && staticPage.Length == 0,
            truncated = confirmed.Length >= effectiveLimit || staticMatches.Length > effectiveLimit,
            limit = effectiveLimit,
            nextActions = new[]
            {
                "Use get_module_definition with startLine and endLine around the returned lineNumber.",
                "Use search_config_text for page or low-code configuration callers."
            }
        };
    }

    public async Task<object> GetCalleesAsync(
        string schema,
        string name,
        int? limit,
        CancellationToken cancellationToken)
    {
        var caller = await GetObjectAsync(
            schema,
            name,
            ["V", "P", "PC", "FN", "IF", "TF", "FS", "FT", "TR"],
            cancellationToken);
        var effectiveLimit = _options.Limits.ClampRows(limit);
        var dependencyTask = LoadDependencyEdgesForObjectAsync(caller.ObjectId, incoming: false, cancellationToken);
        var moduleTask = GetModuleDefinitionCoreAsync(caller.Schema, caller.Name, cancellationToken);
        await Task.WhenAll(dependencyTask, moduleTask);
        var dependencyEdges = dependencyTask.Result;
        var confirmed = dependencyEdges
            .Where(edge => edge.FromObjectId == caller.ObjectId)
            .OrderBy(edge => edge.ToSchema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(edge => edge.ToName, StringComparer.OrdinalIgnoreCase)
            .Take(effectiveLimit)
            .ToArray();
        var module = moduleTask.Result;
        var analysis = TsqlScriptAnalyzer.Analyze(module.Definition);
        var staticCalls = BuildCalleeCallSites(module.Definition, analysis.ObjectReferences, effectiveLimit);
        var dynamicWarnings = analysis.Diagnostics
            .Where(diagnostic => diagnostic.Category == "dynamic_sql_unverified")
            .ToArray();

        return new
        {
            caller = new
            {
                caller.Schema,
                caller.Name,
                type = ObjectTypeMapper.ToPublicType(caller.Type)
            },
            confirmedCallees = confirmed.Select(edge => new
            {
                schema = edge.ToSchema,
                name = edge.ToName,
                type = ObjectTypeMapper.ToPublicType(edge.ToType),
                source = "sys.sql_expression_dependencies",
                confidence = 1.0,
                lineNumber = (int?)null,
                columnNumber = (int?)null,
                context = "Confirmed dependency; SQL Server metadata does not retain source line."
            }).ToArray(),
            staticCallSites = staticCalls,
            dynamicSqlWarnings = dynamicWarnings,
            notFound = confirmed.Length == 0 && staticCalls.Length == 0,
            truncated = confirmed.Length >= effectiveLimit || staticCalls.Length >= effectiveLimit,
            limit = effectiveLimit
        };
    }

    public async Task<object> GetDependencyGraphAsync(
        string schema,
        string name,
        string direction,
        int maxDepth,
        int? limit,
        CancellationToken cancellationToken)
    {
        var normalizedDirection = direction.Trim().ToLowerInvariant();
        if (normalizedDirection is not ("callers" or "callees" or "both"))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "direction must be callers, callees, or both.");
        }

        var effectiveDepth = Math.Clamp(maxDepth, 1, 8);
        var effectiveLimit = _options.Limits.ClampRows(limit);
        var root = await GetObjectAsync(
            schema,
            name,
            ["U", "V", "P", "PC", "FN", "IF", "TF", "FS", "FT", "TR"],
            cancellationToken);
        var allEdges = await LoadDependencyEdgesAsync(cancellationToken);
        var selectedEdges = new List<DependencyEdge>();
        var selectedKeys = new HashSet<(int From, int To)>();
        var visitedDepth = new Dictionary<int, int> { [root.ObjectId] = 0 };
        var queue = new Queue<(int ObjectId, int Depth)>();
        queue.Enqueue((root.ObjectId, 0));
        var truncated = false;

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current.Depth >= effectiveDepth)
            {
                continue;
            }

            var adjacent = allEdges.Where(edge =>
                (normalizedDirection is "callees" or "both" && edge.FromObjectId == current.ObjectId)
                || (normalizedDirection is "callers" or "both" && edge.ToObjectId == current.ObjectId));
            foreach (var edge in adjacent)
            {
                if (selectedKeys.Add((edge.FromObjectId, edge.ToObjectId)))
                {
                    if (selectedEdges.Count >= effectiveLimit)
                    {
                        truncated = true;
                        break;
                    }

                    selectedEdges.Add(edge);
                }

                var nextObjectId = edge.FromObjectId == current.ObjectId
                    ? edge.ToObjectId
                    : edge.FromObjectId;
                if (!visitedDepth.TryGetValue(nextObjectId, out var knownDepth)
                    || knownDepth > current.Depth + 1)
                {
                    visitedDepth[nextObjectId] = current.Depth + 1;
                    queue.Enqueue((nextObjectId, current.Depth + 1));
                }
            }

            if (truncated)
            {
                break;
            }
        }

        var nodes = selectedEdges
            .SelectMany(edge => new[]
            {
                new DependencyGraphNode(
                    edge.FromObjectId,
                    edge.FromSchema,
                    edge.FromName,
                    ObjectTypeMapper.ToPublicType(edge.FromType),
                    visitedDepth.GetValueOrDefault(edge.FromObjectId)),
                new DependencyGraphNode(
                    edge.ToObjectId,
                    edge.ToSchema,
                    edge.ToName,
                    ObjectTypeMapper.ToPublicType(edge.ToType),
                    visitedDepth.GetValueOrDefault(edge.ToObjectId))
            })
            .Append(new DependencyGraphNode(
                root.ObjectId,
                root.Schema,
                root.Name,
                ObjectTypeMapper.ToPublicType(root.Type),
                0))
            .GroupBy(node => node.ObjectId)
            .Select(group => group.OrderBy(node => node.Depth).First())
            .OrderBy(node => node.Depth)
            .ThenBy(node => node.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(node => node.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new
        {
            root = new { root.Schema, root.Name, type = ObjectTypeMapper.ToPublicType(root.Type) },
            direction = normalizedDirection,
            maxDepth = effectiveDepth,
            nodes,
            edges = selectedEdges.Select(edge => new
            {
                from = new { schema = edge.FromSchema, name = edge.FromName, type = ObjectTypeMapper.ToPublicType(edge.FromType) },
                to = new { schema = edge.ToSchema, name = edge.ToName, type = ObjectTypeMapper.ToPublicType(edge.ToType) },
                source = "sys.sql_expression_dependencies",
                confidence = 1.0
            }).ToArray(),
            nodeCount = nodes.Length,
            edgeCount = selectedEdges.Count,
            truncated,
            limit = effectiveLimit
        };
    }

    public async Task<object> FindUsageAsync(
        string name,
        string? schema,
        string[]? objectTypes,
        string? matchMode,
        int? limit,
        string? cursor,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "name is required.");
        }

        var effectiveMatchMode = NormalizeUsageMatchMode(matchMode);
        var effectiveLimit = _options.Limits.ClampRows(limit);
        var fingerprint = ComputeSha256Hex(string.Join(
            "\n",
            name.Trim(),
            schema?.Trim() ?? string.Empty,
            effectiveMatchMode,
            string.Join(",", ObjectTypeMapper.MapModuleTypes(objectTypes))));
        var offset = DecodeCursor(cursor, fingerprint);

        var dependencyTask = FindUsageDependencyMatchesAsync(name.Trim(), schema, objectTypes, cancellationToken);
        var columnTask = FindUsageColumnMatchesAsync(name.Trim(), schema, cancellationToken);
        var moduleTask = FindUsageModuleMatchesAsync(
            name.Trim(),
            schema,
            objectTypes,
            effectiveMatchMode,
            cancellationToken);
        await Task.WhenAll(dependencyTask, columnTask, moduleTask);

        var allMatches = dependencyTask.Result
            .Concat(columnTask.Result)
            .Concat(moduleTask.Result)
            .GroupBy(
                match => new
                {
                    match.SourceKind,
                    match.Schema,
                    match.ObjectName,
                    match.ObjectType,
                    match.MatchKind,
                    match.LineNumber,
                    match.ColumnNumber,
                    match.MatchedText
                })
            .Select(group => group.OrderByDescending(match => match.Confidence).First())
            .OrderByDescending(match => match.Confidence)
            .ThenBy(match => match.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(match => match.ObjectType, StringComparer.OrdinalIgnoreCase)
            .ThenBy(match => match.ObjectName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(match => match.LineNumber ?? int.MaxValue)
            .ThenBy(match => match.ColumnNumber ?? int.MaxValue)
            .ToArray();

        if (offset > allMatches.Length)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Pagination cursor is beyond the available result set.",
                $"offset={offset}, resultCount={allMatches.Length}",
                "Restart find_usage without cursor.");
        }

        var page = allMatches.Skip(offset).Take(effectiveLimit).ToArray();
        var nextOffset = offset + page.Length;
        var hasMore = nextOffset < allMatches.Length;
        var nextCursor = hasMore ? EncodeCursor(nextOffset, fingerprint) : null;
        var columnMatches = page.Where(match => match.SourceKind == "column").ToArray();
        var moduleMatches = page.Where(match => match.SourceKind is "module" or "dependency").ToArray();
        var sections = new
        {
            columnMatches = new
            {
                count = columnMatches.Length,
                total = allMatches.Count(match => match.SourceKind == "column")
            },
            moduleMatches = new
            {
                count = moduleMatches.Length,
                total = allMatches.Count(match => match.SourceKind is "module" or "dependency")
            }
        };
        var hint = hasMore
            ? "Use nextRequest.cursor for the next stable page, or narrow schema/objectTypes/matchMode."
            : null;

        return new
        {
            name,
            schema,
            matchMode = effectiveMatchMode,
            matches = page,
            columnMatches,
            moduleMatches,
            columnMatchCount = columnMatches.Length,
            moduleMatchCount = moduleMatches.Length,
            totalMatchCount = allMatches.Length,
            limit = effectiveLimit,
            cursor,
            nextCursor,
            hasMore,
            truncated = hasMore,
            sections,
            resultInfo = BuildResultInfo(
                page.Length,
                effectiveLimit,
                hasMore,
                hint,
                hasMore ? "page" : null,
                sections),
            nextRequest = hasMore
                ? new
                {
                    connection = _options.ConnectionName,
                    database = _connectionFactory.CurrentDatabase,
                    name,
                    schema,
                    objectTypes,
                    matchMode = effectiveMatchMode == "ranked" ? null : effectiveMatchMode,
                    limit = effectiveLimit,
                    cursor = nextCursor
                }
                : null,
            hint
        };
    }

    public async Task<object> SearchConfigTextAsync(
        string keyword,
        string? profile,
        int? limit,
        bool includeTargets,
        bool usableOnly,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var terms = SplitKeyword(keyword);
        if (terms.Count == 0)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "keyword is required.");
        }

        var targets = _options.TextSearch.Targets
            .Where(target => target.Enabled)
            .Where(target => string.IsNullOrWhiteSpace(profile)
                || string.Equals(target.Profile, profile, StringComparison.OrdinalIgnoreCase))
            .Where(IsValidTextSearchTarget)
            .ToArray();

        if (targets.Length == 0)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "No text search targets are configured for search_config_text.",
                string.IsNullOrWhiteSpace(profile) ? null : $"profile={profile}",
                "Select an enabled text search profile on the bound database.");
        }

        var effectiveLimit = _options.Limits.ClampRows(limit);
        var tables = targets.DistinctBy(t => BuildTargetKey(t.Schema, t.Table), StringComparer.OrdinalIgnoreCase).ToArray();
        var columnLookup = await LoadTextSearchTargetColumnsAsync(tables, cancellationToken);
        var fingerprint = ComputeSha256Hex(JsonSerializer.Serialize(new
        {
            tool = "search_config_text.v4", _options.ConnectionName, keyword, profile, usableOnly,
            sources = targets.Select(target => new
            {
                target,
                missing = BuildTextSearchTargetValidation(target, columnLookup).MissingColumns,
                usableColumn = FindUsableColumn(target, columnLookup)
            })
        }));
        var offset = DecodeCursor(cursor, fingerprint);
        var result = await CollectConfigPageAsync(targets, columnLookup, offset, effectiveLimit, (target, take) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var usableColumn = FindUsableColumn(target, columnLookup);
            return SearchConfigTextTargetAsync(target, terms, take, usableColumn, usableOnly, cancellationToken);
        });
        var page = result.Items;
        var hasMore = result.HasMore;
        var incomplete = result.Coverage.Any(c => c.MissingColumns.Length > 0 || c.Status != "searched");
        var nextCursor = hasMore ? EncodeCursor(offset + page.Length, fingerprint) : null;
        var hint = hasMore
            ? "Use nextRequest.cursor for more matches. Check coverage for skipped or unavailable columns."
            : incomplete ? "Some configuration sources were unavailable. Check coverage before excluding references." : null;

        return new
        {
            keyword,
            profile,
            includeTargets,
            usableOnly,
            configuredTargetCount = targets.Length,
            searchedTargetCount = result.Searched.Length,
            usableAwareTargetCount = result.Searched.Count(target => FindUsableColumn(target, columnLookup) is not null),
            searchedTargets = includeTargets
                ? result.Searched.Select(target => BuildTextSearchTargetSummary(target, FindUsableColumn(target, columnLookup))).ToArray()
                : null,
            incomplete,
            coverage = result.Coverage.GroupBy(c => c.Profile, StringComparer.OrdinalIgnoreCase).Select(group => new
            {
                profile = group.Key,
                configured = group.Count(),
                searched = group.Count(c => c.Status is "searched" or "partial" or "limit_reached"),
                fetched = group.Sum(c => c.Fetched),
                returned = group.Sum(c => c.Returned),
                hasMore = group.Sum(c => c.Fetched) > group.Sum(c => c.Consumed),
                notSearched = group.Count(c => c.Status == "not_searched"),
                unavailable = group.Count(c => c.Status is "missing_table_or_not_visible" or "missing_text_column" or "schema_changed"),
                sources = group.Where(c => includeTargets || c.Status != "searched").ToArray()
            }).ToArray(),
            items = page,
            count = page.Length,
            cursor,
            nextCursor,
            hasMore,
            truncated = hasMore,
            limit = effectiveLimit,
            resultInfo = BuildResultInfo(page.Length, effectiveLimit, hasMore, hint, hasMore ? "page" : null),
            nextRequest = hasMore
                ? new
                {
                    connection = _options.ConnectionName,
                    database = _connectionFactory.CurrentDatabase,
                    keyword,
                    profile,
                    limit = effectiveLimit,
                    includeTargets,
                    usableOnly,
                    cursor = nextCursor
                }
                : null,
            hint
        };
    }

    public async Task<object> VerifyConfigPatchFileAsync(
        string filePath,
        string? profile,
        bool includeValues,
        CancellationToken cancellationToken)
    {
        var file = GetReadableCompareFile(filePath);
        var script = (await SqlFileTextDecoder.ReadSqlFileAsync(file.FullName, cancellationToken, MaxCompareFileBytes)).Text;
        return await VerifyConfigPatchFileAsync(file.FullName, script, profile, includeValues, cancellationToken,
            (sql, parameters, token) => QueryAsync(sql, parameters, reader => reader.GetNullableString("current_value"), token));
    }

    internal async Task<object> VerifyConfigPatchFileAsync(
        string filePath,
        string script,
        string? profile,
        bool includeValues,
        CancellationToken cancellationToken,
        Func<string, SqlParameter[], CancellationToken, Task<List<string?>>> readRows)
    {
        var analysis = ConfigPatchAnalyzer.Analyze(script);
        var targets = _options.TextSearch.Targets
            .Where(target => target.Enabled)
            .Where(target => string.IsNullOrWhiteSpace(profile)
                             || target.Profile.Equals(profile, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var items = new List<object>();
        var verifiedTargets = new HashSet<TextSearchTargetOptions>();
        var metadataCandidates = new List<(int Index, ConfigPatchExpectation Patch, TextSearchTargetOptions[] Targets)>();
        foreach (var patch in analysis.Patches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tableTargets = targets.Where(target =>
                    target.Schema.Equals(patch.Schema, StringComparison.OrdinalIgnoreCase)
                    && target.Table.Equals(patch.Table, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var matchingTargets = tableTargets
                .Where(target => target.TextColumn.Equals(patch.Column, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (matchingTargets.Length != 1)
            {
                if (matchingTargets.Length == 0 && tableTargets.Any(target => IsMetadataColumn(target, patch.Column)))
                {
                    metadataCandidates.Add((items.Count, patch, tableTargets));
                }

                items.Add(new
                {
                    patch.Schema,
                    patch.Table,
                    patch.Column,
                    patch.Line,
                    patch.Operation,
                    deploymentState = "inconclusive",
                    status = matchingTargets.Length == 0 ? "target_not_allowlisted" : "target_ambiguous",
                    warning = "The patch target must match exactly one enabled textSearch target."
                });
                continue;
            }

            var target = matchingTargets[0];
            var allowedLocators = GetConfigPatchLocatorColumns(target);
            var locators = patch.Predicates
                .Where(predicate => allowedLocators.Contains(predicate.Column))
                .GroupBy(predicate => predicate.Column, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.Last())
                .ToArray();
            if (locators.Length == 0)
            {
                items.Add(new
                {
                    patch.Schema,
                    patch.Table,
                    patch.Column,
                    patch.Line,
                    patch.Operation,
                    deploymentState = "inconclusive",
                    status = "locator_missing",
                    warning = "No equality predicate on an allow-listed locator column was found."
                });
                continue;
            }

            var parameters = locators.Select((locator, index) => new SqlParameter(
                    $"@locator{index}",
                    SqlDbType.NVarChar,
                    4000)
            {
                Value = (object?)locator.Value ?? DBNull.Value
            })
                .ToArray();
            var predicates = locators.Select((locator, index) => locator.Value is null
                    ? $"{QuoteIdentifier(locator.Column)} IS NULL"
                    : $"CONVERT(NVARCHAR(4000), {QuoteIdentifier(locator.Column)})=@locator{index}")
                .ToArray();
            var sql = $"""
                       SELECT TOP (2)
                           current_value=CONVERT(NVARCHAR(MAX), {QuoteIdentifier(target.TextColumn)})
                       FROM {QuoteIdentifier(target.Schema)}.{QuoteIdentifier(target.Table)}
                       WHERE {string.Join(" AND ", predicates)};
                       """;
            var currentRows = await readRows(sql, parameters, cancellationToken);
            if (currentRows.Count != 1)
            {
                items.Add(new
                {
                    profile = target.Profile,
                    patch.Schema,
                    patch.Table,
                    patch.Column,
                    patch.Line,
                    patch.Operation,
                    locator = locators,
                    deploymentState = currentRows.Count == 0 ? "not_deployed" : "inconclusive",
                    status = currentRows.Count == 0 ? "target_row_missing" : "target_row_ambiguous",
                    rowCount = currentRows.Count
                });
                continue;
            }

            var currentValue = currentRows[0];
            verifiedTargets.Add(target);
            var state = ConfigPatchAnalyzer.EvaluateState(patch, currentValue);
            items.Add(new
            {
                profile = target.Profile,
                patch.Schema,
                patch.Table,
                patch.Column,
                patch.Line,
                patch.Operation,
                locator = locators,
                deploymentState = state,
                status = state,
                current = BuildConfigValueSummary(currentValue, includeValues),
                expected = patch.Operation == "set_literal"
                    ? BuildConfigValueSummary(patch.ExpectedValue, includeValues)
                    : null,
                replace = patch.Operation == "replace"
                    ? new
                    {
                        oldValueSha256 = patch.OldValue is null ? null : ComputeSha256Hex(patch.OldValue),
                        newValueSha256 = patch.NewValue is null ? null : ComputeSha256Hex(patch.NewValue),
                        oldValue = includeValues ? TruncateConfigValue(patch.OldValue) : null,
                        newValue = includeValues ? TruncateConfigValue(patch.NewValue) : null
                    }
                    : null
            });
        }

        // Metadata may precede the text assignment. Only skip it after a unique row was read on this table.
        foreach (var (index, patch, tableTargets) in metadataCandidates)
        {
            if (tableTargets.Any(verifiedTargets.Contains))
            {
                items[index] = new
                {
                    patch.Schema,
                    patch.Table,
                    patch.Column,
                    patch.Line,
                    patch.Operation,
                    deploymentState = "skipped",
                    status = "metadata_column_skipped"
                };
            }
        }

        var states = items.Select(item => JsonSerializer.SerializeToElement(item, JsonResponse.Options))
            .Select(item => item.GetProperty("deploymentState").GetString() ?? "inconclusive")
            .Where(state => state != "skipped")
            .ToArray();
        var deploymentState = AggregateDeploymentState(states);
        return new
        {
            filePath,
            profile,
            validationMode = "static_parse_and_allowlisted_readonly_lookup",
            executed = false,
            databaseWritten = false,
            syntaxValid = analysis.SyntaxValid,
            patchCount = analysis.Patches.Length,
            verifiedCount = states.Length,
            deploymentState,
            statusCounts = states.GroupBy(state => state, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase),
            diagnostics = analysis.Diagnostics,
            items
        };

        static bool IsMetadataColumn(TextSearchTargetOptions target, string column) =>
            column.Equals(target.UpdatedByColumn, StringComparison.OrdinalIgnoreCase)
            || column.Equals(target.CreatedByColumn, StringComparison.OrdinalIgnoreCase)
            || column.Equals(target.UpdatedAtColumn, StringComparison.OrdinalIgnoreCase)
            || column.Equals(target.CreatedAtColumn, StringComparison.OrdinalIgnoreCase)
            || target.LabelColumns.Contains(column, StringComparer.OrdinalIgnoreCase)
            || column.ToLowerInvariant() is "version_number" or "version_no" or "version"
                or "update_user" or "update_time" or "create_user" or "create_time"
                or "updated_by" or "updated_at" or "created_by" or "created_at";
    }

    public async Task<object> FindFieldConsumersAsync(
        string column,
        string? schema,
        string? profile,
        int? limit,
        CancellationToken cancellationToken)
    {
        var columnsTask = FindColumnAsync(column, true, limit, null, cancellationToken);
        var usageTask = FindUsageAsync(
            column,
            schema,
            null,
            "exact_identifier",
            limit,
            null,
            cancellationToken);
        var configTask = SearchConfigTextAsync(
            column,
            profile,
            limit,
            includeTargets: false,
            usableOnly: false,
            cursor: null,
            cancellationToken);
        await Task.WhenAll(columnsTask, usageTask, configTask);
        return new
        {
            column,
            schema,
            databaseColumns = columnsTask.Result,
            moduleConsumers = usageTask.Result,
            configuredConsumers = configTask.Result,
            nextActions = new[]
            {
                "Use describe_table(mode=shape or write_contract) for the owning table.",
                "Use get_module_definition on returned module line numbers.",
                "Use profile_column to inspect actual values and length/format quality."
            }
        };
    }

    public async Task<object> FindPageByConfiguredReferenceAsync(
        string name,
        string referenceKind,
        string? profile,
        int? limit,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "name is required.");
        }

        var configuredMatches = await SearchConfigTextAsync(
            name,
            profile,
            limit,
            includeTargets: false,
            usableOnly: false,
            cursor: null,
            cancellationToken);
        return new
        {
            referenceKind,
            name,
            configuredMatches,
            fields = new[]
            {
                "locator",
                "label",
                "contentKind",
                "usable",
                "matchColumn",
                "matchedTerm",
                "snippet"
            },
            hint = "Results depend on allow-listed textSearch.targets; use includeTargets on search_config_text to inspect configured coverage."
        };
    }

    internal sealed record SqlSourceFile(string Path, string Encoding, long ByteLength);

    // Per-call state keeps error suggestions tied to the exact text validated, without logging file contents.
    internal sealed class SqlInput(string? sql, string? sqlFile)
    {
        internal string? Text { get; private set; }

        internal SqlTemplateReplacement[] Replacements { get; private set; } = [];
        internal string? InlineSql => sql;

        internal object WithAdvice(object result)
        {
            if (!string.IsNullOrWhiteSpace(sqlFile) || sql is not { Length: > 4000 })
            {
                return result;
            }

            var payload = JsonSerializer.SerializeToNode(result, JsonResponse.Options)!.AsObject();
            payload["advice"] = $"Inline SQL was {sql.Length} chars. For iterative tuning or repeated runs, save it to a local .sql file, edit in place, and pass sqlFile.";
            return payload;
        }

        internal async Task<(string Sql, SqlSourceFile? SourceFile)> ResolveAsync(
            CancellationToken cancellationToken, IReadOnlyDictionary<string, object?>? templateValues = null)
        {
            var (text, source) = await ReadAsync(cancellationToken);
            var template = ApplySqlTemplateValues(text, templateValues);
            Text = template.Sql;
            Replacements = template.Replacements;
            return (Text, source);
        }

        private async Task<(string Sql, SqlSourceFile? SourceFile)> ReadAsync(CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(sqlFile))
            {
                if (string.IsNullOrWhiteSpace(sql))
                {
                    throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Either 'sql' or 'sqlFile' is required.");
                }

                return (sql, null);
            }

            if (!string.IsNullOrWhiteSpace(sql))
            {
                throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Specify either 'sql' or 'sqlFile', not both.");
            }

            var file = await SqlFileTextDecoder.ReadSqlFileAsync(sqlFile, cancellationToken);
            return (file.Text, new SqlSourceFile(file.FullPath, file.EncodingName, file.ByteLength));
        }
    }

    internal int ResolveCommandTimeoutSeconds(int? requested)
    {
        var limits = _options.Limits;
        if (requested < 1 || requested > limits.MaxCommandTimeoutSeconds)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid,
                $"timeoutSeconds must be between 1 and {limits.MaxCommandTimeoutSeconds}.",
                hint: "Omit timeoutSeconds to use the configured command timeout.");
        }

        return requested ?? limits.CommandTimeoutSeconds;
    }

    internal static string NormalizeRowFormat(string? rowFormat)
    {
        return rowFormat switch
        {
            null or "objects" => "objects",
            "compact" or "array" => "compact",
            _ => throw new SqlMcpException(ErrorCodes.ConfigInvalid, "rowFormat must be one of: objects, compact.")
        };
    }

    public Task<object> ExplainQueryPlanAsync(
        string? sql = null,
        bool includeXml = false,
        CancellationToken cancellationToken = default,
        string? sqlFile = null,
        int? timeoutSeconds = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
        => ExplainQueryPlanCoreAsync(new SqlInput(sql, sqlFile), includeXml, cancellationToken, timeoutSeconds, templateValues, sessionContext);

    internal async Task<object> ExplainQueryPlanCoreAsync(
        SqlInput input,
        bool includeXml,
        CancellationToken cancellationToken,
        int? timeoutSeconds,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
    {
        var commandTimeout = ResolveCommandTimeoutSeconds(timeoutSeconds);
        var (sql, sourceFile) = await input.ResolveAsync(cancellationToken, templateValues);
        var context = ValidateSessionContext(sessionContext);
        _sqlGuard.ValidateShowplanQuery(sql, _connectionFactory.CurrentDatabase);

        var stopwatch = Stopwatch.StartNew();
        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);

        await using var session = new ReadonlySession(connection, commandTimeout);
        await session.StartAsync(context, cancellationToken, showplan: true);
        await using var command = CreateCommand(connection, sql, commandTimeout);
        command.Transaction = session.Transaction;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var plans = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!reader.IsDBNull(0))
            {
                var plan = Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? string.Empty;
                plans.Add(sourceFile is null ? plan : RemoveShowplanStatementText(plan));
            }
        }

        stopwatch.Stop();
        return input.WithAdvice(new
        {
            sourceFile,
            statementCount = plans.Count,
            summary = SummarizeShowplanXml(plans),
            xmlIncluded = includeXml,
            showplanXml = includeXml ? plans : null,
            elapsedMs = stopwatch.ElapsedMilliseconds
        });
    }

    internal static string RemoveShowplanStatementText(string plan)
    {
        // StatementText would expose file contents in both the summary and the optional plan XML.
        var document = XDocument.Parse(plan);
        document.Descendants().Attributes().Where(a => a.Name.LocalName == "StatementText").Remove();
        return document.ToString(SaveOptions.DisableFormatting);
    }

    public Task<object> ExplainQueryPlanSummaryAsync(
        string? sql = null,
        CancellationToken cancellationToken = default,
        string? sqlFile = null,
        int? timeoutSeconds = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
        => ExplainQueryPlanAsync(sql, false, cancellationToken, sqlFile, timeoutSeconds, templateValues, sessionContext);

    public Task<object> DescribeQueryResultAsync(
        string? sql = null,
        IReadOnlyDictionary<string, object?>? parameters = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        CancellationToken cancellationToken = default,
        string? sqlFile = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
        => DescribeQueryResultCoreAsync(new SqlInput(sql, sqlFile), parameters, templateValues, cancellationToken, sessionContext);

    internal async Task<object> DescribeQueryResultCoreAsync(
        SqlInput input,
        IReadOnlyDictionary<string, object?>? parameters,
        IReadOnlyDictionary<string, object?>? templateValues,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
    {
        var (sql, sourceFile) = await input.ResolveAsync(cancellationToken, templateValues);
        var context = ValidateSessionContext(sessionContext);
        _sqlGuard.ValidateReadonlyQuery(sql, _connectionFactory.CurrentDatabase);

        var parameterSpecs = BuildUserSqlParameters(parameters);
        const string metadataSql = """
                                   SELECT
                                       column_ordinal,
                                       name,
                                       is_nullable,
                                       system_type_name,
                                       system_type_id,
                                       max_length,
                                       precision,
                                       scale,
                                       collation_name,
                                       error_number,
                                       error_severity,
                                       error_state,
                                       error_message
                                   FROM sys.dm_exec_describe_first_result_set(@tsql, @params, 0)
                                   ORDER BY CASE WHEN column_ordinal IS NULL THEN 2147483647 ELSE column_ordinal END;
                                   """;

        var rows = await QueryAsync(
            metadataSql,
            [
                new("@tsql", SqlDbType.NVarChar, -1) { Value = sql },
                new("@params", SqlDbType.NVarChar, -1)
                {
                    Value = parameterSpecs.Count == 0
                        ? DBNull.Value
                        : BuildParameterDefinitionList(parameterSpecs)
                }
            ],
            reader => new QueryResultColumnMetadata(
                reader.GetNullableInt32("column_ordinal"),
                reader.GetNullableString("name"),
                reader.GetNullableInt32("is_nullable"),
                reader.GetNullableString("system_type_name"),
                reader.GetNullableInt32("system_type_id"),
                reader.GetNullableInt32("max_length"),
                reader.GetNullableInt32("precision"),
                reader.GetNullableInt32("scale"),
                reader.GetNullableString("collation_name"),
                reader.GetNullableInt32("error_number"),
                reader.GetNullableInt32("error_severity"),
                reader.GetNullableInt32("error_state"),
                reader.GetNullableString("error_message")),
            cancellationToken, sessionContext: context);

        var error = rows.FirstOrDefault(row => row.ErrorNumber is not null);

        var result = new
        {
            ok = error is null,
            sourceFile,
            parameters = parameterSpecs.Select(ToParameterSummary).ToArray(),
            template = input.Replacements.Length == 0
                ? null
                : new
                {
                    applied = input.Replacements.Any(replacement => replacement.Applied),
                    replacements = input.Replacements.Select(replacement => new
                    {
                        replacement.Placeholder,
                        replacement.Applied,
                        replacement.Occurrences,
                        replacement.ValueLength
                    }).ToArray()
                },
            columns = rows
                .Where(row => row.ColumnOrdinal is not null)
                .Select(row => new
                {
                    ordinal = row.ColumnOrdinal,
                    row.Name,
                    nullable = row.IsNullable == 1,
                    systemTypeName = row.SystemTypeName,
                    row.SystemTypeId,
                    maxLengthBytes = row.MaxLength,
                    maxLengthCharacters = NormalizeResultMaxLengthCharacters(row.MaxLength, row.SystemTypeName),
                    row.Precision,
                    row.Scale,
                    row.CollationName
                })
                .ToArray(),
            columnCount = rows.Count(row => row.ColumnOrdinal is not null),
            error = error is null
                ? null
                : new
                {
                    errorNumber = error.ErrorNumber,
                    errorSeverity = error.ErrorSeverity,
                    errorState = error.ErrorState,
                    errorMessage = error.ErrorMessage
                }
        };
        return error is null ? input.WithAdvice(result) : result;
    }

    internal static object BuildResultColumn(string name, string key, int ordinal, string dataType, DbColumn? schema)
    {
        if (schema is null)
        {
            return new { name, key, ordinal, dataType };
        }

        var type = dataType.ToLowerInvariant();
        var maxLength = schema.ColumnSize;
        // SqlClient uses 255 (byte.MaxValue) as a sentinel when precision or scale does not apply.
        var precision = schema.NumericPrecision == byte.MaxValue ? null : schema.NumericPrecision;
        var scale = schema.NumericScale == byte.MaxValue ? null : schema.NumericScale;
        // SqlClient reports (max) as the provider's largest character or byte count.
        if ((type == "nvarchar" && maxLength > 4000) || (type is ("varchar" or "varbinary") && maxLength > 8000))
        {
            maxLength = -1;
        }

        var sqlType = type switch
        {
            "nvarchar" or "varchar" or "varbinary" when maxLength == -1 => $"{type}(max)",
            "nchar" or "nvarchar" or "char" or "varchar" or "binary" or "varbinary" when maxLength > 0 => $"{type}({maxLength})",
            "decimal" or "numeric" when precision is not null && scale is not null => $"{type}({precision},{scale})",
            "datetime2" or "datetimeoffset" or "time" when scale is not null => $"{type}({scale})",
            _ => dataType
        };

        return new { name, key, ordinal, dataType, sqlType, nullable = schema.AllowDBNull, maxLength, precision, scale };
    }

    internal sealed record ReadonlyResultSet(
        object[] Columns,
        List<object> Rows,
        bool RowLimitTruncated,
        int TextValuesTruncated,
        string[] ColumnsWithTruncatedText,
        long EstimatedBytes)
    {
        internal object ToBatchResultSet(int index, int maxRows, int maxTextLength)
        {
            return new
            {
                index,
                columns = Columns,
                rows = Rows,
                rowCount = Rows.Count,
                truncated = RowLimitTruncated || TextValuesTruncated > 0,
                truncation = new
                {
                    rowLimitTruncated = RowLimitTruncated,
                    textValuesTruncated = TextValuesTruncated,
                    columnsWithTruncatedText = ColumnsWithTruncatedText,
                    maxRows,
                    maxTextLength
                }
            };
        }
    }

    internal async Task<ReadonlyResultSet> ReadResultSetAsync(
        DbDataReader reader, int maxRows, int offset, bool includeColumnTypes, string rowFormat,
        long estimatedBytes, CancellationToken cancellationToken)
    {
        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        var keys = QueryResultShape.BuildColumnKeys(names);
        var schema = includeColumnTypes ? reader.GetColumnSchema() : null;
        var columns = new object[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            columns[i] = BuildResultColumn(names[i], keys[i], i, reader.GetDataTypeName(i), schema?[i]);
        }

        var rows = new List<object>();
        var truncation = new QueryValueTruncationInfo();
        var rowLimitTruncated = false;
        var resultLimitBytes = _options.Limits.MaxResultMb * 1024L * 1024L;
        var sourceRowIndex = 0;
        while (await reader.ReadAsync(cancellationToken))
        {
            if (sourceRowIndex++ < offset)
            {
                continue;
            }

            if (rows.Count >= maxRows)
            {
                rowLimitTruncated = true;
                break;
            }

            if (rowFormat == "compact")
            {
                var values = new object?[names.Length];
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = ReadCell(i);
                }

                rows.Add(values);
            }
            else
            {
                var fields = new Dictionary<string, object?>(names.Length, StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < keys.Length; i++)
                {
                    fields[keys[i]] = ReadCell(i);
                }

                rows.Add(fields);
            }

            if (estimatedBytes > resultLimitBytes)
            {
                throw new SqlMcpException(
                    ErrorCodes.ResultTooLarge,
                    "Query result exceeded configured maxResultMb.",
                    $"Estimated payload exceeded {_options.Limits.MaxResultMb} MB.",
                    "Reduce selected columns, add filters, or lower maxRows.");
            }
        }

        object? ReadCell(int ordinal)
        {
            var value = ReadValue(reader, ordinal, truncation);
            estimatedBytes += EstimateBytes(value);
            return value;
        }

        return new ReadonlyResultSet(columns, rows, rowLimitTruncated, truncation.TextValuesTruncated,
            truncation.ColumnsWithTruncatedText.OrderBy(column => column).ToArray(), estimatedBytes);
    }

    public Task<object> RunReadonlyQueryAsync(
        string? sql = null,
        IReadOnlyDictionary<string, object?>? parameters = null,
        int? maxRows = null,
        string? cursor = null,
        CancellationToken cancellationToken = default,
        string? sqlFile = null,
        int? timeoutSeconds = null,
        bool includeColumnTypes = false,
        string? rowFormat = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
        => RunReadonlyQueryCoreAsync(new SqlInput(sql, sqlFile), parameters, maxRows, cursor, cancellationToken, timeoutSeconds, includeColumnTypes, rowFormat, templateValues, sessionContext);

    internal async Task<object> RunReadonlyQueryCoreAsync(
        SqlInput input,
        IReadOnlyDictionary<string, object?>? parameters,
        int? maxRows,
        string? cursor,
        CancellationToken cancellationToken,
        int? timeoutSeconds,
        bool includeColumnTypes,
        string? rowFormat,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
    {
        var commandTimeout = ResolveCommandTimeoutSeconds(timeoutSeconds);
        rowFormat = NormalizeRowFormat(rowFormat);
        var (sql, sourceFile) = await input.ResolveAsync(cancellationToken, templateValues);
        var context = ValidateSessionContext(sessionContext);
        _sqlGuard.ValidateReadonlyQuery(sql, _connectionFactory.CurrentDatabase);

        var parameterSpecs = BuildUserSqlParameters(parameters);
        var effectiveMaxRows = _options.Limits.ClampRows(maxRows);
        var fingerprintText = $"run_readonly_query\n{sql}\n{JsonSerializer.Serialize(parameters, JsonResponse.Options)}";
        if (context is not null)
        {
            fingerprintText += $"\n{JsonSerializer.Serialize(context.OrderBy(pair => pair.Key, StringComparer.Ordinal))}";
        }

        var fingerprint = ComputeSha256Hex(fingerprintText);
        var offset = DecodeCursor(cursor, fingerprint);
        var stopwatch = Stopwatch.StartNew();

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var session = new ReadonlySession(connection, commandTimeout);
        await session.StartAsync(context, cancellationToken);
        await using var command = CreateCommand(
            connection,
            $"SET LOCK_TIMEOUT {_options.Limits.LockTimeoutMs};\n{sql}", commandTimeout);
        command.Transaction = session.Transaction;
        foreach (var parameter in parameterSpecs.Select(CreateSqlParameter))
        {
            command.Parameters.Add(parameter);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var (columns, rows, rowLimitTruncated, textValuesTruncated, columnsWithTruncatedText, estimatedBytes) =
            await ReadResultSetAsync(reader, effectiveMaxRows, offset, includeColumnTypes, rowFormat, 0, cancellationToken);

        stopwatch.Stop();
        var queryTruncated = rowLimitTruncated || textValuesTruncated > 0;
        var truncationReasons = new List<string>();
        if (rowLimitTruncated)
        {
            truncationReasons.Add("maxRows");
        }

        if (textValuesTruncated > 0)
        {
            truncationReasons.Add("maxTextLength");
        }

        var hint = rowLimitTruncated
            ? "Add WHERE filters, select fewer rows, or raise maxRows within the configured server cap."
            : textValuesTruncated > 0
                ? "Use read_lob with a one-row/one-column SELECT for complete text, resumable chunks, or full-value searchTerms."
                : null;

        var nextCursor = rowLimitTruncated
            ? EncodeCursor(offset + rows.Count, fingerprint)
            : null;

        var result = BuildReadonlyQueryResult(
            columns,
            rows,
            queryTruncated,
            cursor,
            nextCursor,
            rowLimitTruncated,
            textValuesTruncated,
            columnsWithTruncatedText,
            effectiveMaxRows,
            _options.Limits.MaxTextLength,
            _options.Limits.MaxResultMb,
            estimatedBytes,
            truncationReasons.Count == 0 ? null : string.Join(",", truncationReasons),
            hint,
            input.InlineSql ?? sql,
            parameters,
            parameterSpecs.Select(ToParameterSummary).ToArray(),
            stopwatch.ElapsedMilliseconds,
            sourceFile, rowFormat, includeColumnTypes, timeoutSeconds, templateValues, sessionContext,
            _options.ConnectionName, _connectionFactory.CurrentDatabase);
        result = input.WithAdvice(result);
        EnsureQueryResultBudget(result);
        return result;
    }

    public Task<object> RunReadonlyBatchAsync(
        string? sql = null,
        IReadOnlyDictionary<string, object?>? parameters = null,
        int? maxRows = null,
        CancellationToken cancellationToken = default,
        string? sqlFile = null,
        int? timeoutSeconds = null,
        bool includeColumnTypes = false,
        string? rowFormat = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
        => RunReadonlyBatchCoreAsync(new SqlInput(sql, sqlFile), parameters, maxRows, cancellationToken, timeoutSeconds, includeColumnTypes, rowFormat, templateValues, sessionContext);

    internal async Task<object> RunReadonlyBatchCoreAsync(
        SqlInput input,
        IReadOnlyDictionary<string, object?>? parameters,
        int? maxRows,
        CancellationToken cancellationToken,
        int? timeoutSeconds,
        bool includeColumnTypes,
        string? rowFormat,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
    {
        var commandTimeout = ResolveCommandTimeoutSeconds(timeoutSeconds);
        rowFormat = NormalizeRowFormat(rowFormat);
        var (sql, sourceFile) = await input.ResolveAsync(cancellationToken, templateValues);
        var context = ValidateSessionContext(sessionContext);
        _sqlGuard.ValidateReadonlyBatch(sql, _connectionFactory.CurrentDatabase);
        var parameterSpecs = BuildUserSqlParameters(parameters);
        var effectiveMaxRows = _options.Limits.ClampRows(maxRows);
        var stopwatch = Stopwatch.StartNew();
        var resultSets = new List<object>();
        object[] lastColumns = [];
        List<object> lastRows = [];
        var rowLimitTruncated = false;
        var totalTextValuesTruncated = 0;
        var columnsWithTruncatedText = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long estimatedBytes = 0;
        var resultSetCount = 0;
        var totalRowCount = 0;

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using (var session = new ReadonlySession(connection, commandTimeout))
        {
            await session.StartAsync(context, cancellationToken, batch: true);
            await using var command = CreateCommand(
                connection,
                $"SET NOCOUNT ON; SET LOCK_TIMEOUT {_options.Limits.LockTimeoutMs};\n{sql}", commandTimeout);
            command.Transaction = session.Transaction;
            foreach (var parameter in parameterSpecs.Select(CreateSqlParameter))
            {
                command.Parameters.Add(parameter);
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            do
            {
                if (reader.FieldCount <= 0)
                {
                    while (await reader.ReadAsync(cancellationToken))
                    {
                    }

                    continue;
                }

                resultSetCount++;
                var set = await ReadResultSetAsync(
                    reader, effectiveMaxRows, 0, includeColumnTypes, rowFormat, estimatedBytes, cancellationToken);
                estimatedBytes = set.EstimatedBytes;
                totalRowCount += set.Rows.Count;
                rowLimitTruncated |= set.RowLimitTruncated;
                totalTextValuesTruncated += set.TextValuesTruncated;
                columnsWithTruncatedText.UnionWith(set.ColumnsWithTruncatedText);
                lastColumns = set.Columns;
                lastRows = set.Rows;
                resultSets.Add(set.ToBatchResultSet(resultSetCount - 1, effectiveMaxRows, _options.Limits.MaxTextLength));
            }
            while (await reader.NextResultAsync(cancellationToken));
        }

        stopwatch.Stop();
        var truncated = rowLimitTruncated || totalTextValuesTruncated > 0;
        var truncationReasons = new List<string>();
        if (rowLimitTruncated)
        {
            truncationReasons.Add("maxRows");
        }

        if (totalTextValuesTruncated > 0)
        {
            truncationReasons.Add("maxTextLength");
        }

        var result = BuildReadonlyBatchResult(
            lastColumns,
            lastRows,
            resultSets,
            resultSetCount,
            totalRowCount,
            rowLimitTruncated,
            totalTextValuesTruncated,
            columnsWithTruncatedText.OrderBy(column => column).ToArray(),
            effectiveMaxRows,
            _options.Limits.MaxRows,
            _options.Limits.MaxTextLength,
            _options.Limits.MaxResultMb,
            estimatedBytes,
            truncationReasons.Count == 0 ? null : string.Join(",", truncationReasons),
            parameterSpecs.Select(ToParameterSummary).ToArray(),
            stopwatch.ElapsedMilliseconds,
            sourceFile, rowFormat, _options.ConnectionName, _connectionFactory.CurrentDatabase);
        result = input.WithAdvice(result);
        EnsureQueryResultBudget(result);
        return result;
    }

    internal static object BuildReadonlyQueryResult(
        IReadOnlyList<object> columns,
        IReadOnlyList<object> rows,
        bool truncated,
        string? cursor,
        string? nextCursor,
        bool rowLimitTruncated,
        int textValuesTruncated,
        string[] columnsWithTruncatedText,
        int maxRows,
        int maxTextLength,
        int maxResultMb,
        long estimatedBytes,
        string? truncationReason,
        string? hint,
        string sql,
        IReadOnlyDictionary<string, object?>? requestParameters,
        object[] parameterSummaries,
        long elapsedMs,
        SqlSourceFile? sourceFile = null,
        string rowFormat = "objects",
        bool includeColumnTypes = false,
        int? timeoutSeconds = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null,
        string? connection = null,
        string? database = null)
    {
        Dictionary<string, object?>? nextRequest = null;
        if (rowLimitTruncated)
        {
            nextRequest = new()
            {
                ["connection"] = connection,
                ["database"] = database,
                ["sql"] = sourceFile is null ? sql : null,
                ["sqlFile"] = sourceFile?.Path,
                ["rowFormat"] = rowFormat,
                ["includeColumnTypes"] = includeColumnTypes,
                ["timeoutSeconds"] = timeoutSeconds,
                ["parameters"] = requestParameters,
                ["maxRows"] = maxRows,
                ["cursor"] = nextCursor
            };
            if (templateValues is { Count: > 0 })
            {
                nextRequest["templateValues"] = templateValues;
            }

            if (sessionContext is { Count: > 0 })
            {
                nextRequest["sessionContext"] = sessionContext;
            }
        }

        return new
        {
            sourceFile,
            rowFormat,
            columns,
            rows,
            rowCount = rows.Count,
            truncated,
            cursor,
            nextCursor,
            hasMore = rowLimitTruncated,
            requiresDeterministicOrder = rowLimitTruncated,
            resultInfo = BuildResultInfo(
                rows.Count,
                maxRows,
                truncated,
                hint,
                truncationReason),
            truncation = new
            {
                rowLimitTruncated,
                textValuesTruncated,
                columnsWithTruncatedText,
                maxRows,
                maxTextLength,
                maxResultMb,
                estimatedBytes,
                reason = truncationReason,
                hint
            },
            nextRequest,
            parameters = parameterSummaries,
            elapsedMs
        };
    }

    internal static object BuildReadonlyBatchResult(
        object[] lastColumns,
        IReadOnlyList<object> lastRows,
        IReadOnlyList<object> resultSets,
        int resultSetCount,
        int totalRowCount,
        bool rowLimitTruncated,
        int textValuesTruncated,
        string[] columnsWithTruncatedText,
        int maxRowsPerResultSet,
        int maxRowsCap,
        int maxTextLength,
        int maxResultMb,
        long estimatedBytes,
        string? truncationReason,
        object[] parameterSummaries,
        long elapsedMs,
        SqlSourceFile? sourceFile = null,
        string rowFormat = "objects",
        string? connection = null,
        string? database = null)
    {
        var truncated = rowLimitTruncated || textValuesTruncated > 0;
        var hint = rowLimitTruncated
            ? "Reuse the original batch with filters or raise maxRows within the cap. Temporary state is per execution, so batches have no cursor."
            : textValuesTruncated > 0
                ? "Use read_lob for complete or chunked LOB values."
                : null;
        var nextRequest = rowLimitTruncated
            ? new
            {
                connection,
                database,
                maxRows = Math.Min(maxRowsPerResultSet * 2, maxRowsCap)
            }
            : null;
        var isSingleResultSet = resultSetCount == 1;
        return new
        {
            sourceFile,
            rowFormat,
            columns = isSingleResultSet ? lastColumns : null,
            rows = isSingleResultSet ? lastRows : null,
            rowCount = isSingleResultSet ? lastRows.Count : (int?)null,
            resultSets = isSingleResultSet ? null : resultSets,
            resultSetCount,
            totalRowCount,
            transactionRolledBack = true,
            businessWritesAllowed = false,
            truncated,
            resultInfo = BuildResultInfo(
                totalRowCount,
                maxRowsPerResultSet * Math.Max(resultSetCount, 1),
                truncated,
                hint,
                truncationReason),
            truncation = new
            {
                resultSetCount,
                rowLimitTruncated,
                textValuesTruncated,
                columnsWithTruncatedText,
                maxRowsPerResultSet,
                maxTextLength,
                maxResultMb,
                estimatedBytes,
                reason = truncationReason,
                hint
            },
            nextRequest,
            parameters = parameterSummaries,
            elapsedMs
        };
    }

    public async Task<object> ReadLobAsync(
        string sql,
        IReadOnlyDictionary<string, object?>? parameters,
        int? chunkSize,
        string? cursor,
        bool inspectBase64GzipXml,
        string? targetElementName,
        string? targetAttributeName,
        string? targetAttributeValue,
        string[]? searchTerms,
        int? searchContextCharacters,
        int? maxMatchesPerTerm,
        CancellationToken cancellationToken,
        long? offset = null)
    {
        if (offset is < 0)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "read_lob offset must be greater than or equal to 0.",
                $"offset={offset}",
                "Pass a non-negative 0-based character or byte offset.");
        }

        if (offset.HasValue && !string.IsNullOrWhiteSpace(cursor))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Specify either offset or cursor for read_lob, not both.",
                null,
                "Use offset for an initial random-access jump, then pass nextCursor on subsequent pages without offset.");
        }

        _sqlGuard.ValidateReadonlyQuery(sql, _connectionFactory.CurrentDatabase);
        var normalizedSearchTerms = LobValueCodec.NormalizeSearchTerms(searchTerms);
        var parameterSpecs = BuildUserSqlParameters(parameters);
        var responseSafeChunkLimit = Math.Max(
            1,
            Math.Min(
                _options.Limits.MaxLobChunkSize,
                _options.Limits.MaxResultMb * 1024 * 1024 / 12));
        var effectiveChunkSize = chunkSize is null or <= 0
            ? Math.Min(65_536, responseSafeChunkLimit)
            : Math.Clamp(chunkSize.Value, 1, responseSafeChunkLimit);
        var fingerprint = LobValueCodec.ComputeSha256Hex(
            Encoding.UTF8.GetBytes(
                $"read_lob\n{CursorDatabase}\n{sql}\n{JsonSerializer.Serialize(parameters, JsonResponse.Options)}"));
        var cursorState = LobValueCodec.DecodeCursor(cursor, fingerprint);
        var effectiveOffset = cursorState?.Offset ?? offset ?? 0;
        var maxLobBytes = _options.Limits.MaxLobMb * 1024L * 1024L;
        var stopwatch = Stopwatch.StartNew();

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            $"SET LOCK_TIMEOUT {_options.Limits.LockTimeoutMs};\n{sql}");
        command.CommandTimeout = _options.Limits.CommandTimeoutSeconds;
        foreach (var parameter in parameterSpecs.Select(CreateSqlParameter))
        {
            command.Parameters.Add(parameter);
        }

        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        if (reader.FieldCount != 1)
        {
            throw new SqlMcpException(
                ErrorCodes.LobShapeInvalid,
                "read_lob requires exactly one selected column.",
                $"fieldCount={reader.FieldCount}",
                "Submit one guarded SELECT that returns one LOB column from one row.",
                errorDetails: new { expectedColumns = 1, actualColumns = reader.FieldCount });
        }

        if (!await reader.ReadAsync(cancellationToken))
        {
            if (cursorState is not null)
            {
                throw LobValueCodec.CreateExpiredCursorForMissingValue(cursorState, "row_missing");
            }

            throw new SqlMcpException(
                ErrorCodes.LobShapeInvalid,
                "read_lob query returned no rows.",
                null,
                "Check the key predicate and target environment.",
                errorDetails: new { expectedRows = 1, actualRows = 0 });
        }

        var columnName = reader.GetName(0);
        var sqlType = reader.GetDataTypeName(0);
        if (reader.IsDBNull(0))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                throw CreateLobMultipleRowsException();
            }

            if (cursorState is not null)
            {
                throw LobValueCodec.CreateExpiredCursorForMissingValue(cursorState, "value_is_null");
            }

            stopwatch.Stop();
            var nullResponse = new
            {
                column = new { name = columnName, dataType = sqlType },
                kind = "null",
                isNull = true,
                totalLengthBytes = 0,
                totalLengthCharacters = (int?)null,
                sha256 = (string?)null,
                cursor,
                nextCursor = (string?)null,
                hasMore = false,
                partial = false,
                truncated = false,
                search = (object?)null,
                parameters = parameterSpecs.Select(ToParameterSummary).ToArray(),
                elapsedMs = stopwatch.ElapsedMilliseconds
            };
            EnsureLobResponseWithinLimit(nullResponse, _options);
            return nullResponse;
        }

        object result;
        if (IsBinaryLobType(sqlType))
        {
            if (normalizedSearchTerms.Length > 0)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "read_lob searchTerms are supported only for text LOBs.",
                    $"dataType={sqlType}",
                    "Remove searchTerms or select a text LOB column.");
            }

            await using var stream = reader.GetStream(0);
            var scan = await LobValueCodec.ScanBinaryAsync(
                stream,
                effectiveOffset,
                effectiveChunkSize,
                maxLobBytes,
                deferCursorBoundaryValidation: cursorState is not null,
                cancellationToken);
            var identity = new LobValueIdentity(
                "binary",
                scan.TotalLengthBytes,
                scan.TotalLengthBytes,
                scan.Sha256,
                "raw-bytes");
            LobValueCodec.ValidateCursorSource(cursorState, identity);
            LobValueCodec.ValidateDeferredCursorBoundary(
                scan.BoundaryError,
                effectiveOffset,
                scan.TotalLengthBytes);
            var nextCursor = scan.Chunk.NextOffsetBytes is long nextOffset
                ? LobValueCodec.EncodeCursor(new LobCursorState(
                    nextOffset,
                    fingerprint,
                    identity.IdentitySha256,
                    identity.IdentityEncoding,
                    identity.Kind,
                    identity.TotalLengthUnits,
                    identity.TotalLengthBytes))
                : null;
            result = new
            {
                column = new { name = columnName, dataType = sqlType },
                kind = "binary",
                isNull = false,
                totalLengthBytes = scan.TotalLengthBytes,
                totalLengthCharacters = (int?)null,
                sha256 = scan.Sha256,
                hashEncoding = "raw-bytes",
                cursorIdentity = new
                {
                    sha256 = identity.IdentitySha256,
                    identityEncoding = identity.IdentityEncoding,
                    identity.TotalLengthUnits,
                    identity.TotalLengthBytes
                },
                chunk = scan.Chunk,
                cursor,
                nextCursor,
                hasMore = nextCursor is not null,
                partial = nextCursor is not null || effectiveOffset > 0,
                truncated = false,
                chunkLimit = responseSafeChunkLimit,
                maxLobMb = _options.Limits.MaxLobMb,
                search = (object?)null,
                inspection = (object?)null,
                parameters = parameterSpecs.Select(ToParameterSummary).ToArray()
            };
        }
        else if (IsTextLobType(sqlType))
        {
            using var textReader = reader.GetTextReader(0);
            var scan = await LobValueCodec.ScanTextAsync(
                textReader,
                effectiveOffset,
                effectiveChunkSize,
                maxLobBytes,
                captureFullText: inspectBase64GzipXml,
                deferCursorBoundaryValidation: cursorState is not null,
                cancellationToken,
                normalizedSearchTerms,
                searchContextCharacters,
                maxMatchesPerTerm,
                searchResultByteBudget: Math.Min(262_144, _options.Limits.MaxResultMb * 1024 * 1024 / 4));
            var identity = new LobValueIdentity(
                "text",
                scan.TotalLengthCharacters,
                scan.TotalLengthUtf8Bytes,
                scan.Sha256Utf16Le,
                "utf-16le-code-units");
            LobValueCodec.ValidateCursorSource(cursorState, identity);
            LobValueCodec.ValidateDeferredCursorBoundary(
                scan.BoundaryError,
                effectiveOffset,
                scan.TotalLengthCharacters);
            var nextCursor = scan.Chunk.NextOffsetCharacters is long nextOffset
                ? LobValueCodec.EncodeCursor(new LobCursorState(
                    nextOffset,
                    fingerprint,
                    identity.IdentitySha256,
                    identity.IdentityEncoding,
                    identity.Kind,
                    identity.TotalLengthUnits,
                    identity.TotalLengthBytes))
                : null;
            var isUnicodeSqlType = sqlType.StartsWith("n", StringComparison.OrdinalIgnoreCase);
            var inspection = inspectBase64GzipXml
                ? ReportPayloadCodec.Inspect(
                    scan.FullText!,
                    _options.Limits.MaxLobMb,
                    targetElementName,
                    targetAttributeName,
                    targetAttributeValue)
                : null;
            result = new
            {
                column = new { name = columnName, dataType = sqlType },
                kind = "text",
                isNull = false,
                totalLengthBytes = scan.TotalLengthUtf8Bytes,
                totalLengthCharacters = scan.TotalLengthCharacters,
                sha256 = scan.Sha256Utf8,
                hashEncoding = "utf-8",
                cursorIdentity = new
                {
                    sha256 = identity.IdentitySha256,
                    identityEncoding = identity.IdentityEncoding,
                    identity.TotalLengthUnits,
                    identity.TotalLengthBytes
                },
                databaseValueHash = new
                {
                    sha256 = isUnicodeSqlType ? scan.Sha256Utf16Le : scan.Sha256Utf8,
                    encoding = isUnicodeSqlType ? "utf-16le" : scan.IsAscii ? "ascii" : "utf-8-normalized",
                    exactSqlStorageBytes = isUnicodeSqlType || scan.IsAscii
                },
                chunk = scan.Chunk,
                cursor,
                nextCursor,
                hasMore = nextCursor is not null,
                partial = nextCursor is not null || effectiveOffset > 0,
                truncated = false,
                chunkLimit = responseSafeChunkLimit,
                maxLobMb = _options.Limits.MaxLobMb,
                search = scan.Search,
                inspection,
                parameters = parameterSpecs.Select(ToParameterSummary).ToArray()
            };
        }
        else
        {
            throw new SqlMcpException(
                ErrorCodes.LobShapeInvalid,
                "read_lob selected a non-LOB data type.",
                $"dataType={sqlType}",
                "Select an nvarchar/varchar/text/xml or varbinary/binary/image column.",
                errorDetails: new { dataType = sqlType });
        }

        if (await reader.ReadAsync(cancellationToken))
        {
            throw CreateLobMultipleRowsException();
        }

        stopwatch.Stop();
        var response = new
        {
            value = result,
            summary = normalizedSearchTerms.Length > 0
                ? "LOB value was hashed in full, searched across the complete text, and returned with bounded match contexts plus a resumable chunk."
                : "LOB value was hashed in full and returned as a bounded, resumable chunk without MaxTextLength truncation.",
            elapsedMs = stopwatch.ElapsedMilliseconds
        };
        EnsureLobResponseWithinLimit(response, _options, _connectionFactory.CachedUserName, stopwatch.ElapsedMilliseconds);
        return response;
    }

    internal static void EnsureLobResponseWithinLimit(object response, SqlServerMcpOptions options,
        string? login = null, long elapsedMs = 0)
    {
        if (JsonResponse.GetSuccessPayloadLengthBytes(response, options, login, elapsedMs)
            > options.Limits.MaxResultMb * 1024L * 1024L)
        {
            throw new SqlMcpException(ErrorCodes.ResultTooLarge,
                "LOB response exceeded the configured result byte limit.",
                null, "Reduce chunkSize, search context/matches, or disable report inspection.");
        }

    }

    public object InspectReportPayload(
        string reportStringBase64,
        string? targetElementName,
        string? targetAttributeName,
        string? targetAttributeValue)
    {
        var inspection = ReportPayloadCodec.Inspect(
            reportStringBase64,
            _options.Limits.MaxLobMb,
            targetElementName,
            targetAttributeName,
            targetAttributeValue);
        return new
        {
            inspection,
            safeForBytePreservingStorage = inspection.ValidationPassed,
            fastReportRenderingValidated = false,
            summary = inspection.ValidationPassed
                ? "Base64/GZip/UTF-8/XML validation passed without reserializing the report bytes."
                : "Container and XML validation passed, but the optional target-node uniqueness assertion failed."
        };
    }

    public object CompareReportPayloads(
        string originalReportStringBase64,
        string candidateReportStringBase64,
        string? targetElementName,
        string? targetAttributeName,
        string? targetAttributeValue,
        string? originalFragmentBase64,
        string? replacementFragmentBase64)
    {
        var original = ReportPayloadCodec.Inspect(
            originalReportStringBase64,
            _options.Limits.MaxLobMb,
            targetElementName,
            targetAttributeName,
            targetAttributeValue);
        var candidate = ReportPayloadCodec.Inspect(
            candidateReportStringBase64,
            _options.Limits.MaxLobMb,
            targetElementName,
            targetAttributeName,
            targetAttributeValue);
        var comparison = ReportPayloadCodec.Compare(original, candidate);
        if ((originalFragmentBase64 is null) != (replacementFragmentBase64 is null))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Both originalFragmentBase64 and replacementFragmentBase64 are required for exact replacement proof.");
        }

        var exactReplacementProof = originalFragmentBase64 is null
            ? null
            : ReportPayloadCodec.ProveExactReplacement(
                original,
                candidate,
                originalFragmentBase64,
                replacementFragmentBase64!);
        return new
        {
            original,
            candidate,
            comparison,
            exactReplacementProof,
            safeForGuardedPatch = ReportPayloadCodec.IsSafeForGuardedPatch(
                candidate,
                comparison,
                exactReplacementProof),
            fastReportRenderingValidated = false,
            summary = comparison.DecompressedExactMatch
                ? "Decompressed report bytes are identical."
                : exactReplacementProof?.Proved == true && comparison.ByteLevelInvariantsPreserved
                    ? "Candidate is exactly one audited byte-fragment replacement and all required invariants are preserved."
                    : exactReplacementProof is null
                        ? "General comparison completed; exact fragment inputs are required before safeForGuardedPatch can be true."
                    : "Report bytes differ and at least one byte-level or structural invariant changed."
        };
    }

    public object ReplaceReportPayloadFragment(
        string originalReportStringBase64,
        string originalFragmentBase64,
        string replacementFragmentBase64,
        string? targetElementName,
        string? targetAttributeName,
        string? targetAttributeValue,
        GuardedReportPatchTarget? patchTarget)
    {
        var build = ReportPayloadCodec.BuildReplacementCandidate(
            originalReportStringBase64,
            originalFragmentBase64,
            replacementFragmentBase64,
            _options.Limits.MaxLobMb,
            targetElementName,
            targetAttributeName,
            targetAttributeValue);
        var patchTargetComplete = patchTarget is not null
                                  && !string.IsNullOrWhiteSpace(patchTarget.Schema)
                                  && !string.IsNullOrWhiteSpace(patchTarget.Table)
                                  && !string.IsNullOrWhiteSpace(patchTarget.KeyColumn)
                                  && !string.IsNullOrWhiteSpace(patchTarget.KeyValue)
                                  && !string.IsNullOrWhiteSpace(patchTarget.KeySqlType)
                                  && !string.IsNullOrWhiteSpace(patchTarget.ReportColumn)
                                  && !string.IsNullOrWhiteSpace(patchTarget.ReportColumnSqlType);
        var response = new
        {
            build.CandidateReportStringBase64,
            original = build.Original,
            candidate = build.Candidate,
            comparison = build.Comparison,
            exactReplacementProof = build.ExactReplacementProof,
            build.SafeForGuardedPatch,
            outputPolicy = build.OutputPolicy,
            build.FastReportRenderingValidated,
            build.ValidationBoundary,
            nextRequest = new
            {
                toolName = "generate_guarded_report_patch",
                readyToCall = patchTargetComplete,
                requiredTargetArguments = patchTargetComplete
                    ? []
                    : new[]
                    {
                        "schema",
                        "table",
                        "keyColumn",
                        "keyValue",
                        "keySqlType",
                        "reportColumn",
                        "reportColumnSqlType"
                    },
                arguments = new
                {
                    schema = patchTarget?.Schema,
                    table = patchTarget?.Table,
                    keyColumn = patchTarget?.KeyColumn,
                    keyValue = patchTarget?.KeyValue,
                    keySqlType = patchTarget?.KeySqlType,
                    reportColumn = patchTarget?.ReportColumn,
                    reportColumnSqlType = patchTarget?.ReportColumnSqlType,
                    originalReportStringBase64,
                    candidateReportStringBase64 = build.CandidateReportStringBase64,
                    originalFragmentBase64,
                    replacementFragmentBase64,
                    targetElementName,
                    targetAttributeName,
                    targetAttributeValue
                }
            },
            toolConnectedToDatabase = false,
            summary = build.SafeForGuardedPatch
                ? patchTargetComplete
                    ? "Built a canonical Base64/GZip candidate by one exact decompressed-byte replacement without XML reserialization. nextRequest is ready for the offline generate_guarded_report_patch call."
                    : "Built a canonical Base64/GZip candidate by one exact decompressed-byte replacement without XML reserialization. Add the listed target arguments before calling generate_guarded_report_patch."
                : "Built an exact decompressed-byte replacement candidate, but one or more patch invariants are not preserved; review comparison and outputPolicy before proceeding."
        };
        var responseLengthBytes = JsonResponse.GetSuccessPayloadLengthBytes(response, _options);
        var maxResultBytes = _options.Limits.MaxResultMb * 1024L * 1024L;
        if (responseLengthBytes > maxResultBytes)
        {
            throw new SqlMcpException(
                ErrorCodes.ResultTooLarge,
                "Offline report replacement result exceeded the configured response limit.",
                $"responseLengthBytes={responseLengthBytes}; maxResultBytes={maxResultBytes}",
                "Use a smaller payload or raise limits.maxResultMb only after reviewing response-size impact.",
                errorDetails: new { responseLengthBytes, maxResultBytes, limitUnit = "bytes" });
        }

        return response;
    }

    public object GenerateGuardedReportPatch(
        string schema,
        string table,
        string keyColumn,
        string keyValue,
        string keySqlType,
        string reportColumn,
        string reportColumnSqlType,
        string originalReportStringBase64,
        string candidateReportStringBase64,
        string originalFragmentBase64,
        string replacementFragmentBase64,
        string? targetElementName,
        string? targetAttributeName,
        string? targetAttributeValue)
    {
        var original = ReportPayloadCodec.Inspect(
            originalReportStringBase64,
            _options.Limits.MaxLobMb,
            targetElementName,
            targetAttributeName,
            targetAttributeValue);
        var candidate = ReportPayloadCodec.Inspect(
            candidateReportStringBase64,
            _options.Limits.MaxLobMb,
            targetElementName,
            targetAttributeName,
            targetAttributeValue);
        var comparison = ReportPayloadCodec.Compare(original, candidate);
        var exactReplacementProof = ReportPayloadCodec.ProveExactReplacement(
            original,
            candidate,
            originalFragmentBase64,
            replacementFragmentBase64);
        var patch = GuardedReportPatchGenerator.Generate(
            schema,
            table,
            keyColumn,
            keyValue,
            keySqlType,
            reportColumn,
            reportColumnSqlType,
            originalReportStringBase64,
            candidateReportStringBase64,
            original,
            candidate,
            comparison,
            exactReplacementProof);
        var patchLengthBytes = Encoding.UTF8.GetByteCount(patch.Script);
        var maxResultBytes = _options.Limits.MaxResultMb * 1024L * 1024L;
        if (patchLengthBytes > maxResultBytes)
        {
            throw new SqlMcpException(
                ErrorCodes.ResultTooLarge,
                "Generated report patch exceeded the configured response limit.",
                $"patchLengthBytes={patchLengthBytes}; maxResultMb={_options.Limits.MaxResultMb}",
                "Review whether embedding both full values is appropriate, then raise limits.maxResultMb deliberately or use a smaller approved payload.");
        }

        return new
        {
            patch,
            patchLengthBytes,
            original,
            candidate,
            comparison,
            exactReplacementProof,
            toolExecutedDatabaseWrite = false,
            defaultExecutionMode = "read_only_preflight",
            fastReportRenderingValidated = false,
            summary = "Generated an auditable patch with exact byte-replacement proof. @Apply=0 performs read-only preflight and exits before locks or UPDATE; the MCP tool executed no database command."
        };
    }

    private static bool IsBinaryLobType(string sqlType)
    {
        return sqlType.Contains("binary", StringComparison.OrdinalIgnoreCase)
               || sqlType.Equals("image", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTextLobType(string sqlType)
    {
        return sqlType.Contains("char", StringComparison.OrdinalIgnoreCase)
               || sqlType.Equals("text", StringComparison.OrdinalIgnoreCase)
               || sqlType.Equals("ntext", StringComparison.OrdinalIgnoreCase)
               || sqlType.Equals("xml", StringComparison.OrdinalIgnoreCase);
    }

    private static SqlMcpException CreateLobMultipleRowsException()
    {
        return new SqlMcpException(
            ErrorCodes.LobShapeInvalid,
            "read_lob query returned more than one row.",
            null,
            "Use a unique key predicate; TOP without a unique predicate is not a substitute for identity.",
            errorDetails: new { expectedRows = 1, actualRows = "more_than_one" });
    }

    public Task<object> BatchMetadataAsync(
        MetadataBatchRequest[] requests,
        CancellationToken cancellationToken)
        => BatchMetadataCoreAsync(requests, cancellationToken, GetModuleDefinitionCoreAsync);

    internal async Task<object> BatchMetadataCoreAsync(
        MetadataBatchRequest[] requests,
        CancellationToken cancellationToken,
        Func<string, string, CancellationToken, Task<ModuleDefinitionInfo>> loadModule)
    {
        if (requests is null || requests.Length == 0)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "requests is required.");
        }

        if (requests.Length > 20)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Too many metadata batch requests.",
                $"count={requests.Length}",
                "Pass at most 20 requests.");
        }

        PreflightBatch(requests);
        cancellationToken.ThrowIfCancellationRequested();
        // Only share source text inside this preflighted batch. Use ordinal keys even on
        // case-insensitive servers so distinct objects are never conflated on a CS database.
        var modules = new ConcurrentDictionary<(string Database, string Schema, string Name), Lazy<Task<ModuleDefinitionInfo>>>();
        Task<ModuleDefinitionInfo> ReadOnce(string schema, string name) =>
            modules.GetOrAdd((_connectionFactory.CurrentDatabase, schema, name),
                key => new Lazy<Task<ModuleDefinitionInfo>>(() => loadModule(key.Schema, key.Name, cancellationToken))).Value;

        var stopwatch = Stopwatch.StartNew();
        var tasks = requests
            .Select((request, index) => ExecuteMetadataBatchItemAsync(index, request, ReadOnce, cancellationToken))
            .ToArray();
        var items = await Task.WhenAll(tasks);
        stopwatch.Stop();
        return new
        {
            count = items.Length,
            succeeded = items.Count(item => item.Ok),
            failed = items.Count(item => !item.Ok),
            parallel = true,
            items,
            elapsedMs = stopwatch.ElapsedMilliseconds
        };
    }

    private async Task<MetadataBatchItemResult> ExecuteMetadataBatchItemAsync(
        int index,
        MetadataBatchRequest? request,
        Func<string, string, Task<ModuleDefinitionInfo>> readModule,
        CancellationToken cancellationToken)
    {
        var itemDatabase = _connectionFactory.CurrentDatabase;
        try
        {
            if (request is null)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    $"requests[{index}] must be an object, not null.");
            }

            var operation = request.Operation?.Trim().ToLowerInvariant();
            var resolvedSchema = request.Schema;
            var resolvedName = request.Name;
            if (operation is "resolve_object" or "describe_table" or "get_indexes" or "get_object_overview" or "get_dependencies"
                or "get_module_definition" or "compare_module_to_file" or "compare_table_to_file"
                && !string.IsNullOrWhiteSpace(request.Name))
            {
                (itemDatabase, resolvedSchema, resolvedName) = _options.ResolveOptionalQualifiedObject(
                    _connectionFactory.CurrentDatabase,
                    request.Schema,
                    request.Name,
                    _connectionFactory.CurrentDatabase);
            }

            using var _ = _connectionFactory.UseDatabase(itemDatabase);
            object result = operation switch
            {
                "resolve_object" => await ResolveObjectAsync(
                    RequireBatchValue(resolvedName, "name", operation),
                    resolvedSchema,
                    request.ObjectTypes,
                    request.Limit,
                    cancellationToken),
                "describe_table" => await DescribeTableAsync(
                    resolvedSchema ?? "dbo",
                    RequireBatchValue(resolvedName, "name", operation),
                    request.Mode,
                    request.Columns,
                    request.IncludeIndexes,
                    request.IncludeConstraints,
                    request.IncludeForeignKeys,
                    request.IncludeDefaults,
                    request.IncludeDescriptions,
                    cancellationToken,
                    request.ColumnPattern,
                    request.IncludeTriggers),
                "get_indexes" => await GetIndexesAsync(
                    resolvedSchema ?? "dbo",
                    RequireBatchValue(resolvedName, "name", operation),
                    cancellationToken),
                "get_object_overview" => await GetObjectOverviewCoreAsync(
                    resolvedSchema ?? "dbo",
                    RequireBatchValue(resolvedName, "name", operation),
                    request.IncludeColumns ?? true,
                    request.IncludeIndexes ?? true,
                    request.IncludeDependencies ?? true,
                    includeTextMatches: false,
                    cancellationToken),
                "get_dependencies" => await GetDependenciesAsync(
                    resolvedSchema ?? "dbo",
                    RequireBatchValue(resolvedName, "name", operation),
                    request.Direction ?? "both",
                    cancellationToken,
                    includeTextMatches: false),
                "find_column" => await FindColumnAsync(
                    RequireBatchValue(request.Column ?? request.Name, "column", operation),
                    request.Exact ?? true,
                    request.Limit,
                    request.Cursor,
                    cancellationToken),
                "get_module_definition" => ProjectModuleDefinition(
                    await readModule(resolvedSchema ?? "dbo", RequireBatchValue(resolvedName, "name", operation)),
                    request.Keyword,
                    request.Keywords,
                    request.StartLine,
                    request.EndLine,
                    request.ContextLines,
                    request.BeforeLines,
                    request.AfterLines,
                    request.MaxMatches,
                    request.Occurrence,
                    request.CollapseOverlaps ?? true,
                    request.IncludeLineNumbers ?? false,
                    request.Outline),
                "compare_module_to_file" => await CompareModuleToFileAsync(
                    resolvedSchema ?? "dbo",
                    RequireBatchValue(resolvedName, "name", operation),
                    RequireBatchValue(request.FilePath, "filePath", operation),
                    request.ContextLines,
                    request.DiffMode ?? "summary",
                    request.MaxHunks,
                    request.MaxDiffLinesPerSide,
                    cancellationToken),
                "compare_table_to_file" => await CompareTableToFileAsync(
                    resolvedSchema ?? "dbo",
                    RequireBatchValue(resolvedName, "name", operation),
                    RequireBatchValue(request.FilePath, "filePath", operation),
                    request.IncludeDetails ?? false,
                    request.IncludeDescriptions ?? false,
                    request.MaxTotalTokens,
                    request.Fields,
                    cancellationToken),
                "verify_config_patch_file" => await VerifyConfigPatchFileAsync(
                    RequireBatchValue(request.FilePath, "filePath", operation),
                    request.Profile,
                    request.IncludeValues ?? false,
                    cancellationToken),
                _ => throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "Unsupported metadata batch operation.",
                    request.Operation,
                    "Use resolve_object, describe_table, get_indexes, get_object_overview, get_dependencies, find_column, get_module_definition, compare_module_to_file, compare_table_to_file, or verify_config_patch_file.")
            };
            return new MetadataBatchItemResult(index, request.Operation ?? string.Empty, itemDatabase, true, result, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SqlMcpException ex)
        {
            return new MetadataBatchItemResult(
                index,
                request?.Operation ?? string.Empty,
                itemDatabase,
                false,
                null,
                new
                {
                    errorCode = ex.ErrorCode,
                    ex.Message,
                    ex.Detail,
                    hint = ex.Hint ?? SqlServerToolService.BuildSqlErrorHint(ex.ErrorCode),
                    ex.SqlErrorNumber,
                    errorDetails = ex.ErrorDetails as SqlConnectionFailure,
                    ex.LineNumber,
                    ex.Suggestions
                });
        }
        catch (Exception ex)
        {
            return new MetadataBatchItemResult(
                index,
                request?.Operation ?? string.Empty,
                itemDatabase,
                false,
                null,
                new
                {
                    errorCode = ErrorCodes.UnknownError,
                    message = ex.Message
                });
        }
    }

    private static string RequireBatchValue(string? value, string field, string? operation)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        throw new SqlMcpException(
            ErrorCodes.ConfigInvalid,
            $"Batch operation '{operation}' requires {field}.");
    }

    private async Task<DbObjectInfo> GetObjectAsync(
        string schema,
        string name,
        string[] typeCodes,
        CancellationToken cancellationToken)
    {
        var parameters = new List<SqlParameter>
        {
            new("@schema", SqlDbType.NVarChar, 128) { Value = schema },
            new("@name", SqlDbType.NVarChar, 128) { Value = name }
        };

        var typePredicates = BuildInPredicate("O.type", "type", typeCodes, parameters);
        var sql = $"""
                   SELECT TOP 1
                       object_id=O.object_id,
                       schema_name=S.name,
                       object_name=O.name,
                       object_type=O.type,
                       object_type_desc=O.type_desc,
                       create_date=O.create_date,
                       modify_date=O.modify_date,
                       description=CONVERT(NVARCHAR(4000), EP.value)
                   FROM sys.objects O
                   INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                   LEFT JOIN sys.extended_properties EP ON EP.class=1
                       AND EP.major_id=O.object_id
                       AND EP.minor_id=0
                       AND EP.name=N'MS_Description'
                   WHERE S.name=@schema
                       AND O.name=@name
                       AND {typePredicates};
                   """;

        var rows = await QueryAsync(
            sql,
            parameters,
            reader => new DbObjectInfo(
                reader.GetInt32("object_id"),
                reader.GetString("schema_name"),
                reader.GetString("object_name"),
                reader.GetString("object_type").Trim(),
                reader.GetString("object_type_desc"),
                reader.GetDateTime("create_date"),
                reader.GetDateTime("modify_date"),
                reader.GetNullableString("description")),
            cancellationToken);

        return rows.SingleOrDefault()
            ?? throw new SqlMcpException(ErrorCodes.ObjectNotFound, $"Object '{schema}.{name}' was not found.");
    }

    private async Task<StructureObjectResolution> GetStructureObjectAsync(
        string schema,
        string name,
        CancellationToken cancellationToken)
    {
        var mappedName = MapStructureObjectName(name);
        if (mappedName is null)
        {
            return new StructureObjectResolution(
                await GetObjectAsync(schema, name, ["U", "V"], cancellationToken),
                schema,
                name,
                null,
                false,
                false);
        }

        try
        {
            return new StructureObjectResolution(
                await GetObjectAsync(schema, mappedName, ["U", "V"], cancellationToken),
                schema,
                name,
                mappedName,
                true,
                false);
        }
        catch (SqlMcpException ex) when (ex.ErrorCode == ErrorCodes.ObjectNotFound)
        {
            return new StructureObjectResolution(
                await GetObjectAsync(schema, name, ["U", "V"], cancellationToken),
                schema,
                name,
                mappedName,
                false,
                true);
        }
    }

    internal static string? MapStructureObjectName(string name)
    {
        string[] prefixes = ["vwpr_", "vwtr_", "vwp_", "vwt_"];
        foreach (var prefix in prefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return name[prefix.Length..];
            }
        }

        return null;
    }

    private static (string Schema, string Name) ParseObjectReference(string name, string? schema)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "name is required.");
        }

        var normalized = name.Trim().Replace("[", string.Empty, StringComparison.Ordinal).Replace("]", string.Empty, StringComparison.Ordinal);
        var parts = normalized.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is 0 or > 2)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Object reference must contain at most schema and object name.",
                name,
                "Use a two-part name such as dbo.ObjectName.");
        }

        var effectiveSchema = parts.Length == 2 ? parts[0] : string.IsNullOrWhiteSpace(schema) ? "dbo" : schema.Trim();
        var effectiveName = parts.Length == 2 ? parts[1] : parts[0];
        if (!IsSafeIdentifier(effectiveSchema) || !IsSafeIdentifier(effectiveName))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Object reference contains an invalid identifier.",
                name);
        }

        return (effectiveSchema, effectiveName);
    }

    private static ObjectResolutionCandidate BuildObjectResolutionCandidate(
        DbObjectInfo row,
        string requestedSchema,
        string requestedName)
    {
        var score = 0;
        var reasons = new List<string>();
        if (row.Schema.Equals(requestedSchema, StringComparison.OrdinalIgnoreCase))
        {
            score += 50;
            reasons.Add("schema_match");
        }

        if (row.Name.Equals(requestedName, StringComparison.OrdinalIgnoreCase))
        {
            score += 1000;
            reasons.Add("exact_name");
        }

        var normalizedRequested = NormalizeObjectSearchName(requestedName);
        var normalizedCandidate = NormalizeObjectSearchName(row.Name);
        if (normalizedCandidate.Equals(normalizedRequested, StringComparison.OrdinalIgnoreCase))
        {
            score += 800;
            reasons.Add("normalized_name_match");
        }
        else if (row.Name.Contains(requestedName, StringComparison.OrdinalIgnoreCase))
        {
            score += 600;
            reasons.Add("candidate_contains_input");
        }
        else if (requestedName.Contains(row.Name, StringComparison.OrdinalIgnoreCase))
        {
            score += 450;
            reasons.Add("input_contains_candidate");
        }

        var distance = ComputeLevenshteinDistance(
            normalizedRequested.ToUpperInvariant(),
            normalizedCandidate.ToUpperInvariant());
        var maxLength = Math.Max(normalizedRequested.Length, normalizedCandidate.Length);
        var similarity = maxLength == 0 ? 1.0 : 1.0 - (double)distance / maxLength;
        if (similarity >= 0.35)
        {
            score += (int)Math.Round(similarity * 400, MidpointRounding.AwayFromZero);
            reasons.Add($"name_similarity_{similarity:0.00}");
        }

        var physicalName = MapStructureObjectName(row.Name);
        if (physicalName is not null)
        {
            reasons.Add("view_prefix_mapping");
        }

        return new ObjectResolutionCandidate(
            row.Schema,
            row.Name,
            ObjectTypeMapper.ToPublicType(row.Type),
            row.TypeDesc,
            score,
            similarity,
            reasons.ToArray(),
            physicalName,
            physicalName is null ? "object" : "prefixed_view",
            row.Description);
    }

    private static string NormalizeObjectSearchName(string name)
    {
        var mapped = MapStructureObjectName(name) ?? name;
        return Regex.Replace(
            mapped,
            @"(?:Header|Detail|Hdr|Dtl)$",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    internal static int ComputeLevenshteinDistance(string left, string right)
    {
        if (left.Length == 0)
        {
            return right.Length;
        }

        if (right.Length == 0)
        {
            return left.Length;
        }

        var previous = Enumerable.Range(0, right.Length + 1).ToArray();
        var current = new int[right.Length + 1];
        for (var i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= right.Length; j++)
            {
                var cost = left[i - 1] == right[j - 1] ? 0 : 1;
                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[right.Length];
    }

    private static object? BuildResolutionInfo(StructureObjectResolution resolution)
    {
        if (resolution.MappedName is null)
        {
            return null;
        }

        return new
        {
            requestedSchema = resolution.RequestedSchema,
            requestedName = resolution.RequestedName,
            mappedName = resolution.MappedName,
            resolvedSchema = resolution.Object.Schema,
            resolvedName = resolution.Object.Name,
            resolvedFromPrefix = resolution.ResolvedFromPrefix,
            usedFallback = resolution.UsedFallback
        };
    }

    private static object BuildResultInfo(
        int returned,
        int? limit,
        bool truncated,
        string? hint,
        string? reason = null,
        object? sections = null)
    {
        return new
        {
            returned,
            limit,
            truncated,
            reason,
            hint,
            sections
        };
    }

    private async Task<object?> GetStorageSummaryAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               row_count=SUM(PS.row_count),
                               reserved_mb=CONVERT(decimal(18,2), SUM(AU.total_pages) * 8.0 / 1024.0),
                               used_mb=CONVERT(decimal(18,2), SUM(AU.used_pages) * 8.0 / 1024.0),
                               data_mb=CONVERT(decimal(18,2), SUM(AU.data_pages) * 8.0 / 1024.0)
                           FROM sys.dm_db_partition_stats PS
                           LEFT JOIN sys.allocation_units AU ON AU.container_id=PS.partition_id
                           WHERE PS.object_id=@objectId
                               AND PS.index_id IN (0, 1);
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new
            {
                rowCount = reader.IsDBNull(reader.GetOrdinal("row_count")) ? 0L : Convert.ToInt64(reader.GetValue(reader.GetOrdinal("row_count"))),
                reservedMb = reader.IsDBNull(reader.GetOrdinal("reserved_mb")) ? 0m : reader.GetDecimal(reader.GetOrdinal("reserved_mb")),
                usedMb = reader.IsDBNull(reader.GetOrdinal("used_mb")) ? 0m : reader.GetDecimal(reader.GetOrdinal("used_mb")),
                dataMb = reader.IsDBNull(reader.GetOrdinal("data_mb")) ? 0m : reader.GetDecimal(reader.GetOrdinal("data_mb"))
            },
            cancellationToken);

        return rows.SingleOrDefault();
    }

    private async Task<DependencyEdge[]> LoadDependencyEdgesAsync(CancellationToken cancellationToken)
    {
        var currentDatabase = _connectionFactory.CurrentDatabase;
        var now = DateTimeOffset.UtcNow;
        if (_dependencyEdgeSnapshots.TryGetValue(currentDatabase, out var cached)
            && now - cached.LoadedAt < ModuleCatalogFreshness)
        {
            return cached.Edges;
        }

        await _dependencyEdgeRefreshLock.WaitAsync(cancellationToken);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (_dependencyEdgeSnapshots.TryGetValue(currentDatabase, out cached)
                && now - cached.LoadedAt < ModuleCatalogFreshness)
            {
                return cached.Edges;
            }

            const string sql = """
                               SELECT DISTINCT
                                   from_object_id=F.object_id,
                                   from_schema=FS.name,
                                   from_name=F.name,
                                   from_type=F.type,
                                   to_object_id=T.object_id,
                                   to_schema=TS.name,
                                   to_name=T.name,
                                   to_type=T.type
                               FROM sys.sql_expression_dependencies D
                               INNER JOIN sys.objects F ON F.object_id=D.referencing_id
                               INNER JOIN sys.schemas FS ON FS.schema_id=F.schema_id
                               INNER JOIN sys.objects T ON T.object_id=D.referenced_id
                               INNER JOIN sys.schemas TS ON TS.schema_id=T.schema_id
                               WHERE F.is_ms_shipped=0
                                   AND T.is_ms_shipped=0
                               ORDER BY FS.name, F.name, TS.name, T.name;
                               """;
            var rows = await QueryAsync(
                sql,
                [],
                reader => new DependencyEdge(
                    reader.GetInt32("from_object_id"),
                    reader.GetString("from_schema"),
                    reader.GetString("from_name"),
                    reader.GetString("from_type").Trim(),
                    reader.GetInt32("to_object_id"),
                    reader.GetString("to_schema"),
                    reader.GetString("to_name"),
                    reader.GetString("to_type").Trim()),
                cancellationToken);
            var edges = rows.ToArray();
            _dependencyEdgeSnapshots[currentDatabase] = new DependencyEdgeSnapshot(now, edges);
            return edges;
        }
        finally
        {
            _dependencyEdgeRefreshLock.Release();
        }
    }

    private async Task<DependencyEdge[]> LoadDependencyEdgesForObjectAsync(
        int objectId,
        bool incoming,
        CancellationToken cancellationToken)
    {
        var currentDatabase = _connectionFactory.CurrentDatabase;
        if (_dependencyEdgeSnapshots.TryGetValue(currentDatabase, out var cached)
            && DateTimeOffset.UtcNow - cached.LoadedAt < ModuleCatalogFreshness)
        {
            return cached.Edges
                .Where(edge => incoming
                    ? edge.ToObjectId == objectId
                    : edge.FromObjectId == objectId)
                .ToArray();
        }

        var predicate = incoming
            ? "D.referenced_id=@objectId"
            : "D.referencing_id=@objectId";
        var sql = $"""
                   SELECT DISTINCT
                       from_object_id=F.object_id,
                       from_schema=FS.name,
                       from_name=F.name,
                       from_type=F.type,
                       to_object_id=T.object_id,
                       to_schema=TS.name,
                       to_name=T.name,
                       to_type=T.type
                   FROM sys.sql_expression_dependencies D
                   INNER JOIN sys.objects F ON F.object_id=D.referencing_id
                   INNER JOIN sys.schemas FS ON FS.schema_id=F.schema_id
                   INNER JOIN sys.objects T ON T.object_id=D.referenced_id
                   INNER JOIN sys.schemas TS ON TS.schema_id=T.schema_id
                   WHERE F.is_ms_shipped=0
                       AND T.is_ms_shipped=0
                       AND {predicate}
                   ORDER BY FS.name, F.name, TS.name, T.name;
                   """;
        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new DependencyEdge(
                reader.GetInt32("from_object_id"),
                reader.GetString("from_schema"),
                reader.GetString("from_name"),
                reader.GetString("from_type").Trim(),
                reader.GetInt32("to_object_id"),
                reader.GetString("to_schema"),
                reader.GetString("to_name"),
                reader.GetString("to_type").Trim()),
            cancellationToken);
        return rows.ToArray();
    }

    private async Task<Dictionary<int, ModuleTransactionSignal[]>> LoadModuleTransactionSignalsAsync(
        IReadOnlyList<int> objectIds,
        CancellationToken cancellationToken)
    {
        if (objectIds.Count == 0)
        {
            return [];
        }

        var requestedObjectIds = objectIds.ToHashSet();
        var rows = (await LoadModuleCatalogAsync(cancellationToken))
            .Where(module => requestedObjectIds.Contains(module.ObjectId))
            .Select(module => new
            {
                module.ObjectId,
                module.Definition
            })
            .ToArray();
        var signalRegex = new Regex(
            @"\b(?:BEGIN\s+(?:DISTRIBUTED\s+)?TRAN(?:SACTION)?|COMMIT(?:\s+TRAN(?:SACTION)?)?|ROLLBACK(?:\s+TRAN(?:SACTION)?)?|BEGIN\s+TRY|BEGIN\s+CATCH|XACT_STATE\s*\()",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return rows.ToDictionary(
            row => row.ObjectId,
            row => SplitDefinitionLines(row.Definition)
                .Select((line, index) => new { line, lineNumber = index + 1, match = signalRegex.Match(line) })
                .Where(item => item.match.Success)
                .Select(item => new ModuleTransactionSignal(
                    item.match.Value,
                    item.lineNumber,
                    item.line.Trim()))
                .Take(50)
                .ToArray());
    }

    internal sealed record CalleeCallSite(
        string Schema, string Name, int LineNumber, int ColumnNumber, string Context,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int ContextStartColumn = 0,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int ContextEndColumn = 0)
    {
        public string Type => "procedure";
        public string Source => "module_static_call";
        public double Confidence => 0.90;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool ContextTruncated => ContextStartColumn != 0;
    }

    internal static CalleeCallSite[] BuildCalleeCallSites(
        string definition, IEnumerable<TsqlObjectReference> references, int limit)
    {
        var calls = references.Where(r => r.Kind == "procedure_call").Take(limit).ToArray();
        if (calls.Length == 0) return [];

        var lines = SplitDefinitionLines(definition);
        var counts = calls.CountBy(r => r.Line).ToDictionary();
        return calls.Select(call =>
        {
            var line = call.Line >= 1 && call.Line <= lines.Length ? lines[call.Line - 1] : string.Empty;
            const int width = 500;
            if (counts[call.Line] == 1 || line.Length <= width || call.Column < 1 || call.Column > line.Length)
                return new CalleeCallSite(call.Schema, call.Name, call.Line, call.Column, line.Trim());

            // ScriptDom columns refer to the untrimmed line. Return 1-based inclusive UTF-16 bounds.
            var start = Math.Clamp(call.Column - 1 - 200, 0, line.Length - width);
            var end = start + width;
            if (start > 0 && char.IsSurrogatePair(line, start - 1)) start++;
            if (end < line.Length && char.IsSurrogatePair(line, end - 1)) end--;
            return new CalleeCallSite(call.Schema, call.Name, call.Line, call.Column,
                line[start..end], start + 1, end);
        }).ToArray();
    }

    private async Task<object[]> GetOutgoingDependenciesAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               referenced_server_name=D.referenced_server_name,
                               referenced_database_name=D.referenced_database_name,
                               referenced_schema_name=COALESCE(S.name, D.referenced_schema_name),
                               referenced_entity_name=COALESCE(O.name, D.referenced_entity_name),
                               referenced_minor_name=C.name,
                               referenced_type=O.type,
                               referenced_type_desc=O.type_desc,
                               referenced_class_desc=D.referenced_class_desc,
                               is_caller_dependent=D.is_caller_dependent,
                               is_ambiguous=D.is_ambiguous
                           FROM sys.sql_expression_dependencies D
                           LEFT JOIN sys.objects O ON O.object_id=D.referenced_id
                           LEFT JOIN sys.schemas S ON S.schema_id=O.schema_id
                           LEFT JOIN sys.columns C ON C.object_id=D.referenced_id
                               AND C.column_id=D.referenced_minor_id
                           WHERE D.referencing_id=@objectId
                           ORDER BY referenced_schema_name, referenced_entity_name, referenced_minor_name;
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new
            {
                referencedServer = reader.GetNullableString("referenced_server_name"),
                referencedDatabase = reader.GetNullableString("referenced_database_name"),
                referencedSchema = reader.GetNullableString("referenced_schema_name"),
                referencedName = reader.GetNullableString("referenced_entity_name"),
                referencedColumn = reader.GetNullableString("referenced_minor_name"),
                referencedType = ObjectTypeMapper.ToPublicType(reader.GetNullableString("referenced_type") ?? string.Empty),
                referencedTypeDesc = reader.GetNullableString("referenced_type_desc"),
                referencedClassDesc = reader.GetNullableString("referenced_class_desc"),
                isCallerDependent = reader.GetBoolean("is_caller_dependent"),
                isAmbiguous = reader.GetBoolean("is_ambiguous")
            },
            cancellationToken);

        return rows.Cast<object>().ToArray();
    }

    private async Task<object[]> GetIncomingDependenciesAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               referencing_schema_name=S.name,
                               referencing_entity_name=O.name,
                               referencing_type=O.type,
                               referencing_type_desc=O.type_desc,
                               referenced_minor_name=C.name,
                               is_caller_dependent=D.is_caller_dependent,
                               is_ambiguous=D.is_ambiguous
                           FROM sys.sql_expression_dependencies D
                           INNER JOIN sys.objects O ON O.object_id=D.referencing_id
                           INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                           LEFT JOIN sys.columns C ON C.object_id=D.referenced_id
                               AND C.column_id=D.referenced_minor_id
                           WHERE D.referenced_id=@objectId
                           ORDER BY S.name, O.name, D.referenced_minor_id;
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new
            {
                referencingSchema = reader.GetString("referencing_schema_name"),
                referencingName = reader.GetString("referencing_entity_name"),
                referencingType = ObjectTypeMapper.ToPublicType(reader.GetString("referencing_type")),
                referencingTypeDesc = reader.GetString("referencing_type_desc"),
                referencedColumn = reader.GetNullableString("referenced_minor_name"),
                isCallerDependent = reader.GetBoolean("is_caller_dependent"),
                isAmbiguous = reader.GetBoolean("is_ambiguous")
            },
            cancellationToken);

        return rows.Cast<object>().ToArray();
    }

    private async Task<object[]> GetIncomingTextMatchesAsync(
        string name, int objectId, int limit, CancellationToken cancellationToken)
    {
        // Reuse the per-catalog snapshot shared with find_usage and caller analysis.
        // Literal matching avoids treating brackets and underscores as LIKE patterns.
        var modules = await LoadModuleCatalogAsync(cancellationToken);
        return modules
            .Where(m => m.ObjectId != objectId && m.Definition.Contains(name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(m => m.ModifyDate).ThenBy(m => m.Schema).ThenBy(m => m.Name)
            .Take(limit)
            .Select(m => (object)new
            {
                schema = m.Schema, name = m.Name, type = m.Type, typeDesc = m.TypeDesc,
                matchedSnippet = BuildSnippet(m.Definition, name), modifyDate = m.ModifyDate
            }).ToArray();
    }

    private async Task<UsageMatch[]> FindUsageDependencyMatchesAsync(
        string name,
        string? schema,
        string[]? objectTypes,
        CancellationToken cancellationToken)
    {
        var typeCodes = ObjectTypeMapper.MapModuleTypes(objectTypes);
        var edges = await LoadDependencyEdgesAsync(cancellationToken);
        return edges
            .Where(edge => typeCodes.Contains(edge.FromType, StringComparer.OrdinalIgnoreCase))
            .Where(edge => edge.ToName.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Where(edge => string.IsNullOrWhiteSpace(schema)
                           || edge.ToSchema.Equals(schema, StringComparison.OrdinalIgnoreCase))
            .Select(edge => new UsageMatch(
                "dependency",
                edge.FromSchema,
                edge.FromName,
                ObjectTypeMapper.ToPublicType(edge.FromType),
                ObjectTypeMapper.ToTypeDescription(edge.FromType),
                "sql_expression_dependency",
                $"{edge.ToSchema}.{edge.ToName}",
                null,
                null,
                "Confirmed by sys.sql_expression_dependencies.",
                1.0,
                null))
            .OrderBy(match => match.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(match => match.ObjectType, StringComparer.OrdinalIgnoreCase)
            .ThenBy(match => match.ObjectName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task<UsageMatch[]> FindUsageColumnMatchesAsync(
        string name,
        string? schema,
        CancellationToken cancellationToken)
    {
        var sql = $"""
                   SELECT
                       schema_name=S.name,
                       object_name=O.name,
                       object_type=O.type,
                       object_type_desc=O.type_desc,
                       column_name=C.name,
                       column_id=C.column_id
                   FROM sys.columns C
                   INNER JOIN sys.objects O ON O.object_id=C.object_id
                   INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                   WHERE O.type IN (N'U', N'V')
                       AND O.is_ms_shipped=0
                       AND C.name=@name
                       {(string.IsNullOrWhiteSpace(schema) ? string.Empty : "AND S.name=@schema")}
                   ORDER BY S.name, O.name, C.column_id;
                   """;

        var parameters = new List<SqlParameter>
        {
            new("@name", SqlDbType.NVarChar, 128) { Value = name }
        };

        if (!string.IsNullOrWhiteSpace(schema))
        {
            parameters.Add(new("@schema", SqlDbType.NVarChar, 128) { Value = schema });
        }

        var rows = await QueryAsync(
            sql,
            parameters,
            reader => new UsageMatch(
                "column",
                reader.GetString("schema_name"),
                reader.GetString("object_name"),
                ObjectTypeMapper.ToPublicType(reader.GetString("object_type")),
                reader.GetString("object_type_desc"),
                "exact_column",
                reader.GetString("column_name"),
                null,
                null,
                $"Column ordinal {reader.GetInt32("column_id")}.",
                1.0,
                reader.GetInt32("column_id")),
            cancellationToken);

        return rows.ToArray();
    }

    private async Task<UsageMatch[]> FindUsageModuleMatchesAsync(
        string name,
        string? schema,
        string[]? objectTypes,
        string matchMode,
        CancellationToken cancellationToken)
    {
        var typeCodes = ObjectTypeMapper.MapModuleTypes(objectTypes);
        var catalog = await LoadModuleCatalogAsync(cancellationToken);
        var candidates = catalog
            .Where(module => typeCodes.Contains(module.TypeCode, StringComparer.OrdinalIgnoreCase))
            .Where(module => matchMode == "regex"
                             || module.Definition.Contains(name, StringComparison.OrdinalIgnoreCase));
        return candidates
            .SelectMany(row => AnalyzeUsageMatches(row, name, schema, matchMode))
            .ToArray();
    }

    private async Task<UsageModuleSource[]> LoadModuleCatalogAsync(CancellationToken cancellationToken)
    {
        var currentDatabase = _connectionFactory.CurrentDatabase;
        var now = DateTimeOffset.UtcNow;
        if (_moduleCatalogSnapshots.TryGetValue(currentDatabase, out var cached)
            && now - cached.ValidatedAt < ModuleCatalogFreshness)
        {
            return cached.Modules;
        }

        await _moduleCatalogRefreshLock.WaitAsync(cancellationToken);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (_moduleCatalogSnapshots.TryGetValue(currentDatabase, out cached)
                && now - cached.ValidatedAt < ModuleCatalogFreshness)
            {
                return cached.Modules;
            }

            if (cached is not null)
            {
                var currentVersions = await LoadModuleCatalogVersionsAsync(cancellationToken);
                if (ModuleCatalogVersionsMatch(cached.Versions, currentVersions))
                {
                    var refreshed = cached with { ValidatedAt = now };
                    _moduleCatalogSnapshots[currentDatabase] = refreshed;
                    return refreshed.Modules;
                }
            }

            var modules = await LoadAllModuleSourcesAsync(cancellationToken);
            var snapshot = new ModuleCatalogSnapshot(
                now,
                modules,
                modules.ToDictionary(module => module.ObjectId, module => module.ModifyDate));
            _moduleCatalogSnapshots[currentDatabase] = snapshot;
            return snapshot.Modules;
        }
        finally
        {
            _moduleCatalogRefreshLock.Release();
        }
    }

    private async Task<Dictionary<int, DateTime>> LoadModuleCatalogVersionsAsync(
        CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT object_id=O.object_id, modify_date=O.modify_date
                           FROM sys.sql_modules M
                           INNER JOIN sys.objects O ON O.object_id=M.object_id
                           WHERE O.is_ms_shipped=0
                               AND O.type IN (N'V', N'P', N'PC', N'FN', N'IF', N'TF', N'FS', N'FT', N'TR');
                           """;
        var rows = await QueryAsync(
            sql,
            [],
            reader => new
            {
                ObjectId = reader.GetInt32("object_id"),
                ModifyDate = reader.GetDateTime("modify_date")
            },
            cancellationToken);
        return rows.ToDictionary(row => row.ObjectId, row => row.ModifyDate);
    }

    private async Task<UsageModuleSource[]> LoadAllModuleSourcesAsync(CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               object_id=O.object_id,
                               schema_name=S.name,
                               object_name=O.name,
                               object_type=O.type,
                               object_type_desc=O.type_desc,
                               definition=M.definition,
                               modify_date=O.modify_date
                           FROM sys.sql_modules M
                           INNER JOIN sys.objects O ON O.object_id=M.object_id
                           INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                           WHERE O.is_ms_shipped=0
                               AND O.type IN (N'V', N'P', N'PC', N'FN', N'IF', N'TF', N'FS', N'FT', N'TR')
                           ORDER BY S.name, O.type, O.name;
                           """;
        var rows = await QueryAsync(
            sql,
            [],
            reader =>
            {
                var definition = reader.GetNullableString("definition") ?? string.Empty;
                var typeCode = reader.GetString("object_type").Trim();
                return new UsageModuleSource(
                    reader.GetString("schema_name"),
                    reader.GetString("object_name"),
                    ObjectTypeMapper.ToPublicType(typeCode),
                    reader.GetString("object_type_desc"),
                    definition,
                    reader.GetDateTime("modify_date"),
                    reader.GetInt32("object_id"),
                    typeCode,
                    BuildLineStartOffsets(definition));
            },
            cancellationToken);
        return rows.ToArray();
    }

    private static bool ModuleCatalogVersionsMatch(
        IReadOnlyDictionary<int, DateTime> cached,
        IReadOnlyDictionary<int, DateTime> current)
    {
        return cached.Count == current.Count
               && cached.All(pair =>
                   current.TryGetValue(pair.Key, out var modifyDate)
                   && modifyDate == pair.Value);
    }

    internal static UsageMatch[] AnalyzeUsageMatches(
        UsageModuleSource source,
        string searchText,
        string? schema,
        string matchMode)
    {
        var matches = new List<UsageMatch>();
        var definition = source.Definition;
        var normalizedMode = NormalizeUsageMatchMode(matchMode);
        IEnumerable<(int Index, int Length, string Value)> occurrences;

        if (normalizedMode == "regex")
        {
            Regex regex;
            try
            {
                regex = new Regex(
                    searchText,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(250));
            }
            catch (ArgumentException ex)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "Invalid find_usage regular expression.",
                    ex.Message,
                    "Pass a valid .NET regular expression in name.");
            }

            try
            {
                occurrences = regex.Matches(definition)
                    .Cast<Match>()
                    .Where(match => match.Success && match.Length > 0)
                    .Take(100)
                    .Select(match => (match.Index, match.Length, match.Value))
                    .ToArray();
            }
            catch (RegexMatchTimeoutException ex)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "find_usage regular expression timed out.",
                    ex.Message,
                    "Use a simpler expression without catastrophic backtracking.");
            }
        }
        else
        {
            occurrences = FindLiteralOccurrences(definition, searchText)
                .Take(100)
                .Select(index => (index, searchText.Length, definition.Substring(index, searchText.Length)))
                .ToArray();
        }

        foreach (var occurrence in occurrences)
        {
            var (lineNumber, columnNumber, context) = LocateTextMatch(
                definition,
                occurrence.Index,
                source.LineStartOffsets);
            var isDynamicSql = IsInsideSqlString(definition, occurrence.Index);
            var isComment = IsInsideSqlComment(definition, occurrence.Index);
            var isTwoPart = IsTwoPartIdentifierMatch(definition, occurrence.Index, occurrence.Length, schema);
            var isIdentifier = IsIdentifierBoundaryMatch(definition, occurrence.Index, occurrence.Length);
            var isDeclaration = Regex.IsMatch(
                context,
                @"^\s*(?:CREATE\s+OR\s+ALTER|CREATE|ALTER)\s+(?:PROC(?:EDURE)?|FUNCTION|VIEW|TRIGGER)\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var (matchKind, confidence) = normalizedMode switch
            {
                "regex" => ("regex", 0.70),
                "exact_text" => ("exact_text", 0.90),
                "contains" => ("contains", 0.50),
                "exact_identifier" when isComment => (string.Empty, 0),
                "exact_identifier" when isTwoPart => ("two_part_identifier", 0.99),
                "exact_identifier" when isIdentifier => ("identifier", 0.95),
                "exact_identifier" => (string.Empty, 0),
                _ when isComment => ("comment_text", 0.20),
                _ when isDeclaration => ("module_declaration", 0.85),
                _ when isTwoPart => ("two_part_identifier", 0.99),
                _ when isIdentifier && !isDynamicSql => ("identifier", 0.95),
                _ when isDynamicSql => ("dynamic_sql_string", 0.75),
                _ => ("text_contains", 0.40)
            };

            if (matchKind.Length == 0)
            {
                continue;
            }

            matches.Add(new UsageMatch(
                "module",
                source.Schema,
                source.Name,
                source.Type,
                source.TypeDesc,
                matchKind,
                occurrence.Value,
                lineNumber,
                columnNumber,
                context,
                confidence,
                null));
        }

        return matches.ToArray();
    }

    internal static string NormalizeUsageMatchMode(string? matchMode)
    {
        var normalized = string.IsNullOrWhiteSpace(matchMode)
            ? "ranked"
            : matchMode.Trim().ToLowerInvariant();
        if (normalized is not ("ranked" or "exact_identifier" or "exact_text" or "contains" or "regex"))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Invalid find_usage matchMode.",
                matchMode,
                "Use exact_identifier, exact_text, contains, or regex; omit matchMode for ranked matching.");
        }

        return normalized;
    }

    private static IEnumerable<int> FindLiteralOccurrences(string text, string value)
    {
        if (value.Length == 0)
        {
            yield break;
        }

        var start = 0;
        while (start <= text.Length - value.Length)
        {
            var index = text.IndexOf(value, start, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                yield break;
            }

            yield return index;
            start = index + Math.Max(1, value.Length);
        }
    }

    private static (int LineNumber, int ColumnNumber, string Context) LocateTextMatch(
        string text,
        int index,
        int[]? lineStartOffsets)
    {
        var offsets = lineStartOffsets is { Length: > 0 }
            ? lineStartOffsets
            : BuildLineStartOffsets(text);
        var lineIndex = Array.BinarySearch(offsets, index);
        if (lineIndex < 0)
        {
            lineIndex = Math.Max(0, ~lineIndex - 1);
        }

        var lineNumber = lineIndex + 1;
        var lineStart = offsets[lineIndex];
        var lineEnd = lineIndex + 1 < offsets.Length
            ? Math.Max(lineStart, offsets[lineIndex + 1] - 1)
            : text.Length;
        var context = text[lineStart..lineEnd].TrimEnd('\r');
        if (context.Length > 500)
        {
            var relativeIndex = Math.Max(0, index - lineStart);
            var snippetStart = Math.Max(0, relativeIndex - 200);
            var snippetLength = Math.Min(500, context.Length - snippetStart);
            context = context.Substring(snippetStart, snippetLength);
        }

        return (lineNumber, index - lineStart + 1, context);
    }

    private static int[] BuildLineStartOffsets(string text)
    {
        var offsets = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' && i + 1 < text.Length)
            {
                offsets.Add(i + 1);
            }
        }

        return offsets.ToArray();
    }

    private static bool IsInsideSqlString(string text, int index)
    {
        var inside = false;
        for (var i = 0; i < index; i++)
        {
            if (text[i] != '\'')
            {
                continue;
            }

            if (i + 1 < index && text[i + 1] == '\'')
            {
                i++;
                continue;
            }

            inside = !inside;
        }

        return inside;
    }

    private static bool IsInsideSqlComment(string text, int index)
    {
        var inString = false;
        var inLineComment = false;
        var inBlockComment = false;
        for (var i = 0; i < index; i++)
        {
            if (inLineComment)
            {
                if (text[i] == '\n')
                {
                    inLineComment = false;
                }

                continue;
            }

            if (inBlockComment)
            {
                if (text[i] == '*' && i + 1 < index && text[i + 1] == '/')
                {
                    inBlockComment = false;
                    i++;
                }

                continue;
            }

            if (text[i] == '\'')
            {
                if (inString && i + 1 < index && text[i + 1] == '\'')
                {
                    i++;
                    continue;
                }

                inString = !inString;
                continue;
            }

            if (inString || i + 1 >= index)
            {
                continue;
            }

            if (text[i] == '-' && text[i + 1] == '-')
            {
                inLineComment = true;
                i++;
            }
            else if (text[i] == '/' && text[i + 1] == '*')
            {
                inBlockComment = true;
                i++;
            }
        }

        return inLineComment || inBlockComment;
    }

    private static bool IsTwoPartIdentifierMatch(
        string text,
        int index,
        int length,
        string? schema)
    {
        var windowStart = Math.Max(0, index - 180);
        var windowEnd = Math.Min(text.Length, index + length + 4);
        var window = text[windowStart..windowEnd];
        var schemaPattern = string.IsNullOrWhiteSpace(schema)
            ? @"\[?[A-Za-z_][A-Za-z0-9_$#]*\]?"
            : $@"\[?{Regex.Escape(schema.Trim())}\]?";
        var pattern = $@"(?<![A-Za-z0-9_$#]){schemaPattern}\s*\.\s*(?<target>\[?{Regex.Escape(text.Substring(index, length))}\]?)(?![A-Za-z0-9_$#])";
        return Regex.Matches(window, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            .Cast<Match>()
            .Any(match =>
            {
                var target = match.Groups["target"];
                var targetStart = windowStart + target.Index;
                var targetEnd = targetStart + target.Length;
                return index >= targetStart && index + length <= targetEnd;
            });
    }

    private static bool IsIdentifierBoundaryMatch(string text, int index, int length)
    {
        var left = index;
        var right = index + length;
        if (left > 0 && text[left - 1] == '[')
        {
            left--;
        }

        if (right < text.Length && text[right] == ']')
        {
            right++;
        }

        var leftBoundary = left == 0 || !IsSqlIdentifierCharacter(text[left - 1]);
        var rightBoundary = right >= text.Length || !IsSqlIdentifierCharacter(text[right]);
        return leftBoundary && rightBoundary;
    }

    private static bool IsSqlIdentifierCharacter(char value)
    {
        return char.IsLetterOrDigit(value) || value is '_' or '$' or '#';
    }

    // The same catalog may exist on several replicas. Bind both cursor formats to the route.
    internal string CursorDatabase => _options.Policy is null
        ? _connectionFactory.CurrentDatabase
        : $"{_options.ConnectionName}\n{_options.Server}\n{_connectionFactory.CurrentDatabase}";

    private string EncodeCursor(int offset, string fingerprint)
    {
        var scopedFingerprint = $"{CursorDatabase}\n{fingerprint}";
        var json = JsonSerializer.Serialize(new PaginationCursor(offset, scopedFingerprint), JsonResponse.Options);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private int DecodeCursor(string? cursor, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return 0;
        }

        var scopedFingerprint = $"{CursorDatabase}\n{fingerprint}";
        try
        {
            var base64 = cursor.Trim().Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + ((4 - base64.Length % 4) % 4), '=');
            var value = JsonSerializer.Deserialize<PaginationCursor>(
                Encoding.UTF8.GetString(Convert.FromBase64String(base64)),
                JsonResponse.Options);
            if (value is null
                || value.Offset < 0
                || !string.Equals(value.Fingerprint, scopedFingerprint, StringComparison.Ordinal))
            {
                throw new FormatException();
            }

            return value.Offset;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Invalid or stale pagination cursor.",
                null,
                "Restart the request without cursor.");
        }
    }

    private async Task<TableSchemaModel> LoadTableSchemaModelAsync(
        string schema,
        string name,
        CancellationToken cancellationToken)
    {
        var dbObject = await GetObjectAsync(schema, name, ["U"], cancellationToken);
        const string columnSql = """
                                 SELECT
                                     column_id=C.column_id,
                                     column_name=C.name,
                                     type_schema=SCHEMA_NAME(T.schema_id),
                                     type_name=T.name,
                                     is_user_defined=T.is_user_defined,
                                     max_length=C.max_length,
                                     precision=C.precision,
                                     scale=C.scale,
                                     is_nullable=C.is_nullable,
                                     is_identity=CONVERT(bit, CASE WHEN IC.column_id IS NULL THEN 0 ELSE 1 END),
                                     is_computed=C.is_computed,
                                     computed_definition=CC.definition,
                                     default_constraint_name=DC.name,
                                     default_definition=DC.definition,
                                     description=CONVERT(NVARCHAR(4000), EP.value)
                                 FROM sys.columns C
                                 INNER JOIN sys.types T ON T.user_type_id=C.user_type_id
                                 LEFT JOIN sys.identity_columns IC ON IC.object_id=C.object_id AND IC.column_id=C.column_id
                                 LEFT JOIN sys.computed_columns CC ON CC.object_id=C.object_id AND CC.column_id=C.column_id
                                 LEFT JOIN sys.default_constraints DC ON DC.parent_object_id=C.object_id AND DC.parent_column_id=C.column_id
                                 LEFT JOIN sys.extended_properties EP ON EP.class=1
                                     AND EP.major_id=C.object_id
                                     AND EP.minor_id=C.column_id
                                     AND EP.name=N'MS_Description'
                                 WHERE C.object_id=@objectId
                                 ORDER BY C.column_id;
                                 """;
        var columns = await QueryAsync(
            columnSql,
            [new("@objectId", SqlDbType.Int) { Value = dbObject.ObjectId }],
            reader => new TableColumnSpec(
                reader.GetInt32("column_id"),
                reader.GetString("column_name"),
                TableScriptAnalyzer.BuildDatabaseTypeSignature(
                    reader.GetString("type_schema"),
                    reader.GetString("type_name"),
                    reader.GetBoolean("is_user_defined"),
                    reader.GetInt16("max_length"),
                    reader.GetByte("precision"),
                    reader.GetByte("scale")),
                reader.GetBoolean("is_nullable"),
                reader.GetBoolean("is_identity"),
                reader.GetBoolean("is_computed"),
                TableScriptAnalyzer.NormalizeExpression(reader.GetNullableString("computed_definition")),
                reader.GetNullableString("default_constraint_name"),
                TableScriptAnalyzer.NormalizeExpression(reader.GetNullableString("default_definition")),
                reader.GetNullableString("description")),
            cancellationToken);

        const string indexSql = """
                                SELECT
                                    index_id=I.index_id,
                                    index_name=I.name,
                                    type_desc=I.type_desc,
                                    is_unique=I.is_unique,
                                    is_primary_key=I.is_primary_key,
                                    filter_definition=I.filter_definition,
                                    key_ordinal=IC.key_ordinal,
                                    index_column_id=IC.index_column_id,
                                    is_included_column=IC.is_included_column,
                                    is_descending_key=IC.is_descending_key,
                                    column_name=C.name
                                FROM sys.indexes I
                                LEFT JOIN sys.index_columns IC ON IC.object_id=I.object_id AND IC.index_id=I.index_id
                                LEFT JOIN sys.columns C ON C.object_id=IC.object_id AND C.column_id=IC.column_id
                                WHERE I.object_id=@objectId AND I.index_id>0 AND I.is_hypothetical=0
                                ORDER BY I.index_id, IC.key_ordinal, IC.index_column_id;
                                """;
        var indexRows = await QueryAsync(
            indexSql,
            [new("@objectId", SqlDbType.Int) { Value = dbObject.ObjectId }],
            reader => new IndexRow(
                reader.GetInt32("index_id"),
                reader.GetNullableString("index_name"),
                reader.GetString("type_desc"),
                reader.GetBoolean("is_unique"),
                reader.GetBoolean("is_primary_key"),
                !string.IsNullOrWhiteSpace(reader.GetNullableString("filter_definition")),
                reader.GetNullableString("filter_definition"),
                reader.GetByte("key_ordinal"),
                reader.GetInt32("index_column_id"),
                reader.GetBoolean("is_included_column"),
                reader.GetBoolean("is_descending_key"),
                reader.GetNullableString("column_name")),
            cancellationToken);
        var indexes = indexRows
            .GroupBy(row => row.IndexId)
            .Select(group =>
            {
                var first = group.First();
                return new TableIndexSpec(
                    first.IndexName,
                    first.TypeDesc.StartsWith("CLUSTERED", StringComparison.OrdinalIgnoreCase) ? "CLUSTERED" : "NONCLUSTERED",
                    first.IsUnique,
                    first.IsPrimaryKey,
                    group.Where(row => !row.IsIncludedColumn && row.KeyOrdinal > 0 && row.ColumnName is not null)
                        .OrderBy(row => row.KeyOrdinal)
                        .Select(row => new TableKeyColumnSpec(row.ColumnName!, row.IsDescendingKey))
                        .ToArray(),
                    group.Where(row => row.IsIncludedColumn && row.ColumnName is not null)
                        .OrderBy(row => row.IndexColumnId)
                        .Select(row => row.ColumnName!)
                        .ToArray(),
                    TableScriptAnalyzer.NormalizeExpression(first.FilterDefinition));
            })
            .ToArray();

        const string keySql = """
                              SELECT
                                  constraint_name=KC.name,
                                  constraint_type=KC.type,
                                  column_name=C.name,
                                  key_ordinal=IC.key_ordinal,
                                  is_descending_key=IC.is_descending_key
                              FROM sys.key_constraints KC
                              INNER JOIN sys.index_columns IC ON IC.object_id=KC.parent_object_id AND IC.index_id=KC.unique_index_id AND IC.key_ordinal>0
                              INNER JOIN sys.columns C ON C.object_id=IC.object_id AND C.column_id=IC.column_id
                              WHERE KC.parent_object_id=@objectId
                              ORDER BY KC.name, IC.key_ordinal;
                              """;
        var keyRows = await QueryAsync(
            keySql,
            [new("@objectId", SqlDbType.Int) { Value = dbObject.ObjectId }],
            reader => new
            {
                Name = reader.GetString("constraint_name"),
                Type = reader.GetString("constraint_type").Trim() == "PK" ? "PRIMARY_KEY" : "UNIQUE",
                Column = reader.GetString("column_name"),
                Ordinal = reader.GetByte("key_ordinal"),
                Descending = reader.GetBoolean("is_descending_key")
            },
            cancellationToken);
        var keys = keyRows.GroupBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new TableKeyConstraintSpec(
                group.Key,
                group.First().Type,
                group.OrderBy(row => row.Ordinal).Select(row => new TableKeyColumnSpec(row.Column, row.Descending)).ToArray()))
            .ToArray();

        var defaults = columns
            .Where(column => !string.IsNullOrWhiteSpace(column.DefaultDefinition))
            .Select(column => new TableDefaultConstraintSpec(
                column.DefaultConstraintName,
                column.Name,
                column.DefaultDefinition!))
            .ToArray();
        const string checkSql = """
                                SELECT constraint_name=name, definition
                                FROM sys.check_constraints
                                WHERE parent_object_id=@objectId
                                ORDER BY name;
                                """;
        var checks = await QueryAsync(
            checkSql,
            [new("@objectId", SqlDbType.Int) { Value = dbObject.ObjectId }],
            reader => new TableCheckConstraintSpec(
                reader.GetString("constraint_name"),
                TableScriptAnalyzer.NormalizeExpression(reader.GetNullableString("definition"))),
            cancellationToken);

        const string foreignKeySql = """
                                     SELECT
                                         foreign_key_name=FK.name,
                                         parent_column=PC.name,
                                         referenced_schema=RS.name,
                                         referenced_table=RT.name,
                                         referenced_column=RC.name,
                                         constraint_column_id=FKC.constraint_column_id,
                                         delete_action=FK.delete_referential_action_desc,
                                         update_action=FK.update_referential_action_desc
                                     FROM sys.foreign_keys FK
                                     INNER JOIN sys.foreign_key_columns FKC ON FKC.constraint_object_id=FK.object_id
                                     INNER JOIN sys.columns PC ON PC.object_id=FKC.parent_object_id AND PC.column_id=FKC.parent_column_id
                                     INNER JOIN sys.tables RT ON RT.object_id=FK.referenced_object_id
                                     INNER JOIN sys.schemas RS ON RS.schema_id=RT.schema_id
                                     INNER JOIN sys.columns RC ON RC.object_id=FKC.referenced_object_id AND RC.column_id=FKC.referenced_column_id
                                     WHERE FK.parent_object_id=@objectId
                                     ORDER BY FK.name, FKC.constraint_column_id;
                                     """;
        var foreignKeyRows = await QueryAsync(
            foreignKeySql,
            [new("@objectId", SqlDbType.Int) { Value = dbObject.ObjectId }],
            reader => new
            {
                Name = reader.GetString("foreign_key_name"),
                ParentColumn = reader.GetString("parent_column"),
                ReferencedSchema = reader.GetString("referenced_schema"),
                ReferencedTable = reader.GetString("referenced_table"),
                ReferencedColumn = reader.GetString("referenced_column"),
                Ordinal = reader.GetInt32("constraint_column_id"),
                DeleteAction = reader.GetString("delete_action"),
                UpdateAction = reader.GetString("update_action")
            },
            cancellationToken);
        var foreignKeys = foreignKeyRows.GroupBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new TableForeignKeySpec(
                group.Key,
                group.OrderBy(row => row.Ordinal).Select(row => row.ParentColumn).ToArray(),
                group.First().ReferencedSchema,
                group.First().ReferencedTable,
                group.OrderBy(row => row.Ordinal).Select(row => row.ReferencedColumn).ToArray(),
                group.First().DeleteAction,
                group.First().UpdateAction))
            .ToArray();

        return new TableSchemaModel(
            dbObject.Schema,
            dbObject.Name,
            columns.ToArray(),
            indexes,
            keys,
            defaults,
            checks.ToArray(),
            foreignKeys,
            dbObject.Description);
    }

    private async Task<object[]> GetColumnsAsync(int objectId, CancellationToken cancellationToken)
    {
        var rows = await LoadColumnsAsync(objectId, cancellationToken);
        return FormatStructuredColumns(rows, true, true);
    }

    private async Task<List<ColumnInfo>> LoadColumnsAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               column_id=C.column_id,
                               column_name=C.name,
                               data_type=T.name,
                               max_length=C.max_length,
                               precision=C.precision,
                               scale=C.scale,
                               is_nullable=C.is_nullable,
                               is_identity=CONVERT(bit, CASE WHEN IC.column_id IS NULL THEN 0 ELSE 1 END),
                               is_computed=C.is_computed,
                               computed_definition=CC.definition,
                               default_constraint_name=DC.name,
                               default_definition=DC.definition,
                               description=CONVERT(NVARCHAR(4000), EP.value)
                           FROM sys.columns C
                           INNER JOIN sys.types T ON T.user_type_id=C.user_type_id
                           LEFT JOIN sys.identity_columns IC ON IC.object_id=C.object_id
                               AND IC.column_id=C.column_id
                           LEFT JOIN sys.computed_columns CC ON CC.object_id=C.object_id
                               AND CC.column_id=C.column_id
                           LEFT JOIN sys.default_constraints DC ON DC.parent_object_id=C.object_id
                               AND DC.parent_column_id=C.column_id
                           LEFT JOIN sys.extended_properties EP ON EP.class=1
                               AND EP.major_id=C.object_id
                               AND EP.minor_id=C.column_id
                               AND EP.name=N'MS_Description'
                           WHERE C.object_id=@objectId
                           ORDER BY C.column_id;
                           """;

        return await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new ColumnInfo(
                reader.GetInt32("column_id"),
                reader.GetString("column_name"),
                reader.GetString("data_type"),
                NormalizeMaxLengthBytes(reader.GetInt16("max_length")),
                NormalizeMaxLengthCharacters(reader.GetInt16("max_length"), reader.GetString("data_type")),
                reader.GetByte("precision"),
                reader.GetByte("scale"),
                reader.GetBoolean("is_nullable"),
                reader.GetBoolean("is_identity"),
                reader.GetBoolean("is_computed"),
                reader.GetNullableString("computed_definition"),
                reader.GetNullableString("default_constraint_name"),
                reader.GetNullableString("default_definition"),
                reader.GetNullableString("description")),
            cancellationToken);
    }

    internal static (object[] Columns, DescribeColumnSelection? Selection) FormatDescribeColumns(
        IReadOnlyList<ColumnInfo> rows,
        bool compact,
        bool includeDefaults,
        bool includeDescriptions,
        string[]? selectedColumns,
        string? columnPattern)
    {
        var filter = NormalizeSelectedColumns(selectedColumns).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pattern = string.IsNullOrWhiteSpace(columnPattern) ? null : columnPattern.Trim();
        var parts = pattern?.Split(['*', '%']);
        var matches = rows
            .Where(row => (filter.Count == 0 || filter.Contains(row.Name))
                && (parts is null || MatchesColumnPattern(row.Name, parts)))
            .ToArray();
        var selection = BuildDescribeColumnSelection(selectedColumns, matches, pattern);
        object[] columns = compact
            ? matches.Select(row => FormatCompactColumn(row, includeDefaults, includeDescriptions)).ToArray()
            : FormatStructuredColumns(matches, includeDefaults, includeDescriptions);
        return (columns, selection);
    }

    private static bool MatchesColumnPattern(string name, string[] parts)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (parts.Length == 1)
        {
            return name.Contains(parts[0], comparison);
        }

        // Only * and % are wildcards. Anchor the two ends and match literal segments in order.
        if (!name.StartsWith(parts[0], comparison) || !name.EndsWith(parts[^1], comparison))
        {
            return false;
        }

        var position = parts[0].Length;
        for (var i = 1; i < parts.Length - 1; i++)
        {
            var index = name.IndexOf(parts[i], position, comparison);
            if (index < 0)
            {
                return false;
            }

            position = index + parts[i].Length;
        }

        return position <= name.Length - parts[^1].Length;
    }

    internal static string FormatCompactColumn(ColumnInfo row, bool includeDefaults, bool includeDescriptions)
    {
        var type = row.DataType.ToLowerInvariant() switch
        {
            "nvarchar" or "varchar" or "nchar" or "char" =>
                $"{row.DataType}({(row.MaxLengthCharacters == -1 ? "max" : row.MaxLengthCharacters)})",
            "varbinary" or "binary" => $"{row.DataType}({(row.MaxLengthBytes == -1 ? "max" : row.MaxLengthBytes)})",
            "decimal" or "numeric" => $"{row.DataType}({row.Precision},{row.Scale})",
            "time" or "datetime2" or "datetimeoffset" => $"{row.DataType}({row.Scale})",
            "float" when row.Precision != 53 => $"float({row.Precision})",
            _ => row.DataType
        };
        var text = $"{row.Name}: {type} {(row.Nullable ? "NULL" : "NOT NULL")}";
        if (row.Identity) text += " IDENTITY";
        if (row.Computed) text += " COMPUTED";
        if (includeDefaults && !string.IsNullOrWhiteSpace(row.DefaultDefinition))
        {
            text += $" DEFAULT {row.DefaultDefinition.Trim()}";
        }

        if (includeDescriptions && !string.IsNullOrWhiteSpace(row.Description))
        {
            text += $" -- {row.Description.Trim()}";
        }

        return text;
    }

    private static object[] FormatStructuredColumns(IEnumerable<ColumnInfo> rows, bool includeDefaults, bool includeDescriptions)
    {
        return rows
            .Select(row =>
            {
                var item = new Dictionary<string, object?>
                {
                    ["ordinal"] = row.Ordinal,
                    ["name"] = row.Name,
                    ["dataType"] = row.DataType,
                    ["maxLengthBytes"] = row.MaxLengthBytes,
                    ["maxLengthCharacters"] = row.MaxLengthCharacters,
                    ["precision"] = row.Precision,
                    ["scale"] = row.Scale,
                    ["nullable"] = row.Nullable,
                    ["identity"] = row.Identity,
                    ["computed"] = row.Computed,
                    ["computedDefinition"] = row.ComputedDefinition
                };
                if (includeDefaults)
                {
                    item["defaultConstraintName"] = row.DefaultConstraintName;
                    item["defaultDefinition"] = row.DefaultDefinition;
                }

                if (includeDescriptions)
                {
                    item["description"] = row.Description;
                }

                return (object)item;
            })
            .ToArray();
    }

    private static string[] NormalizeSelectedColumns(string[]? selectedColumns) => selectedColumns?
        .Where(column => !string.IsNullOrWhiteSpace(column))
        .Select(column => column.Trim())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray() ?? [];

    internal static DescribeColumnSelection? BuildDescribeColumnSelection(
        string[]? selectedColumns,
        IReadOnlyCollection<object> returnedColumns,
        string? pattern = null)
    {
        var requested = NormalizeSelectedColumns(selectedColumns);
        if (requested.Length == 0 && pattern is null)
        {
            return null;
        }

        var matchedNames = returnedColumns.Select(column => column switch
        {
            ColumnInfo row => row.Name,
            IReadOnlyDictionary<string, object?> item when item.TryGetValue("name", out var name) => name?.ToString(),
            _ => null
        }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matched = requested.Where(matchedNames.Contains).ToArray();
        var missing = requested.Where(column => !matchedNames.Contains(column)).ToArray();
        return new DescribeColumnSelection(
            requested,
            matched,
            missing,
            missing.Length == 0,
            returnedColumns.Count,
            missing.Length == 0
                ? null
                : pattern is null
                    ? "Some requested columns were not found. Use describe_table without columns or find_objects with column to inspect current names."
                    : "Some requested columns were missing or excluded by columnPattern.",
            pattern);
    }

    private async Task<object[]> GetIndexesCoreAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               index_id=I.index_id,
                               index_name=I.name,
                               type_desc=I.type_desc,
                               is_unique=I.is_unique,
                               is_primary_key=I.is_primary_key,
                               has_filter=I.has_filter,
                               filter_definition=I.filter_definition,
                               key_ordinal=IC.key_ordinal,
                               index_column_id=IC.index_column_id,
                               is_included_column=IC.is_included_column,
                               is_descending_key=IC.is_descending_key,
                               column_name=C.name
                           FROM sys.indexes I
                           LEFT JOIN sys.index_columns IC ON IC.object_id=I.object_id
                               AND IC.index_id=I.index_id
                           LEFT JOIN sys.columns C ON C.object_id=IC.object_id
                               AND C.column_id=IC.column_id
                           WHERE I.object_id=@objectId
                               AND I.index_id>0
                           ORDER BY I.index_id, IC.key_ordinal, IC.index_column_id;
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new IndexRow(
                reader.GetInt32("index_id"),
                reader.GetNullableString("index_name"),
                reader.GetString("type_desc"),
                reader.GetBoolean("is_unique"),
                reader.GetBoolean("is_primary_key"),
                reader.GetBoolean("has_filter"),
                reader.GetNullableString("filter_definition"),
                reader.GetByte("key_ordinal"),
                reader.GetInt32("index_column_id"),
                reader.GetBoolean("is_included_column"),
                reader.GetBoolean("is_descending_key"),
                reader.GetNullableString("column_name")),
            cancellationToken);

        return rows
            .GroupBy(row => row.IndexId)
            .Select(group =>
            {
                var first = group.First();
                return new
                {
                    name = first.IndexName,
                    type = first.TypeDesc,
                    isUnique = first.IsUnique,
                    isPrimaryKey = first.IsPrimaryKey,
                    keyColumns = group
                        .Where(row => !row.IsIncludedColumn && row.KeyOrdinal > 0 && row.ColumnName is not null)
                        .OrderBy(row => row.KeyOrdinal)
                        .Select(row => new { name = row.ColumnName, descending = row.IsDescendingKey })
                        .ToArray(),
                    includedColumns = group
                        .Where(row => row.IsIncludedColumn && row.ColumnName is not null)
                        .OrderBy(row => row.IndexColumnId)
                        .Select(row => row.ColumnName)
                        .ToArray(),
                    filterDefinition = first.HasFilter ? first.FilterDefinition : null
                };
            })
            .Cast<object>()
            .ToArray();
    }

    private async Task<object> GetConstraintsCoreAsync(int objectId, CancellationToken cancellationToken)
    {
        var keyConstraints = await GetKeyConstraintsAsync(objectId, cancellationToken);
        var defaultConstraints = await GetDefaultConstraintsAsync(objectId, cancellationToken);
        var checkConstraints = await GetCheckConstraintsAsync(objectId, cancellationToken);

        return new
        {
            keyConstraints,
            defaultConstraints,
            checkConstraints
        };
    }

    private async Task<object[]> GetKeyConstraintsAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               constraint_name=KC.name,
                               constraint_type=KC.type,
                               constraint_type_desc=KC.type_desc,
                               column_name=C.name,
                               key_ordinal=IC.key_ordinal,
                               is_descending_key=IC.is_descending_key
                           FROM sys.key_constraints KC
                           INNER JOIN sys.index_columns IC ON IC.object_id=KC.parent_object_id
                               AND IC.index_id=KC.unique_index_id
                               AND IC.key_ordinal>0
                           INNER JOIN sys.columns C ON C.object_id=IC.object_id
                               AND C.column_id=IC.column_id
                           WHERE KC.parent_object_id=@objectId
                           ORDER BY KC.name, IC.key_ordinal;
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new
            {
                Name = reader.GetString("constraint_name"),
                Type = reader.GetString("constraint_type"),
                TypeDesc = reader.GetString("constraint_type_desc"),
                ColumnName = reader.GetString("column_name"),
                KeyOrdinal = reader.GetByte("key_ordinal"),
                Descending = reader.GetBoolean("is_descending_key")
            },
            cancellationToken);

        return rows
            .GroupBy(row => row.Name)
            .Select(group =>
            {
                var first = group.First();
                return new
                {
                    name = first.Name,
                    type = first.Type,
                    typeDesc = first.TypeDesc,
                    columns = group.OrderBy(row => row.KeyOrdinal)
                        .Select(row => new { name = row.ColumnName, descending = row.Descending })
                        .ToArray()
                };
            })
            .Cast<object>()
            .ToArray();
    }

    private async Task<object[]> GetDefaultConstraintsAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               constraint_name=DC.name,
                               column_name=C.name,
                               definition=DC.definition
                           FROM sys.default_constraints DC
                           INNER JOIN sys.columns C ON C.object_id=DC.parent_object_id
                               AND C.column_id=DC.parent_column_id
                           WHERE DC.parent_object_id=@objectId
                           ORDER BY C.column_id;
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new
            {
                name = reader.GetString("constraint_name"),
                column = reader.GetString("column_name"),
                definition = reader.GetNullableString("definition")
            },
            cancellationToken);

        return rows.Cast<object>().ToArray();
    }

    private async Task<object[]> GetCheckConstraintsAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               constraint_name=CC.name,
                               definition=CC.definition,
                               is_disabled=CC.is_disabled,
                               is_not_trusted=CC.is_not_trusted
                           FROM sys.check_constraints CC
                           WHERE CC.parent_object_id=@objectId
                           ORDER BY CC.name;
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new
            {
                name = reader.GetString("constraint_name"),
                definition = reader.GetNullableString("definition"),
                isDisabled = reader.GetBoolean("is_disabled"),
                isNotTrusted = reader.GetBoolean("is_not_trusted")
            },
            cancellationToken);

        return rows.Cast<object>().ToArray();
    }

    private async Task<object[]> GetTriggersCoreAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               trigger_id=T.object_id,
                               trigger_name=T.name,
                               event_name=E.type_desc,
                               is_disabled=T.is_disabled,
                               is_instead_of_trigger=T.is_instead_of_trigger,
                               create_date=T.create_date,
                               modify_date=T.modify_date
                           FROM sys.triggers T
                           LEFT JOIN sys.trigger_events E ON E.object_id=T.object_id
                           WHERE T.parent_id=@objectId
                               AND T.is_ms_shipped=0
                           ORDER BY T.name, E.type_desc;
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new TriggerEventRow(
                reader.GetInt32("trigger_id"),
                reader.GetString("trigger_name"),
                reader.GetNullableString("event_name"),
                reader.GetBoolean("is_disabled"),
                reader.GetBoolean("is_instead_of_trigger"),
                reader.GetDateTime("create_date"),
                reader.GetDateTime("modify_date")),
            cancellationToken);

        return GroupTriggerEvents(rows);
    }

    internal sealed record TriggerEventRow(
        int Id, string Name, string? EventName, bool IsDisabled, bool IsInsteadOf, DateTime CreateDate, DateTime ModifyDate);

    internal static object[] GroupTriggerEvents(IEnumerable<TriggerEventRow> rows)
    {
        return rows.GroupBy(row => row.Id).Select(group =>
        {
            var trigger = group.First();
            return new
            {
                trigger.Name,
                trigger.IsDisabled,
                isInsteadOfTrigger = trigger.IsInsteadOf,
                trigger.IsInsteadOf,
                events = group.Select(row => row.EventName).OfType<string>().Distinct().ToArray(),
                trigger.CreateDate,
                trigger.ModifyDate
            };
        }).ToArray();
    }

    private async Task<object[]> GetForeignKeysCoreAsync(int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT
                               foreign_key_name=FK.name,
                               parent_schema=PS.name,
                               parent_table=PT.name,
                               parent_column=PC.name,
                               referenced_schema=RS.name,
                               referenced_table=RT.name,
                               referenced_column=RC.name,
                               constraint_column_id=FKC.constraint_column_id,
                               delete_action=FK.delete_referential_action_desc,
                               update_action=FK.update_referential_action_desc,
                               is_disabled=FK.is_disabled,
                               is_not_trusted=FK.is_not_trusted,
                               direction=CASE WHEN FK.parent_object_id=@objectId THEN N'outgoing' ELSE N'incoming' END
                           FROM sys.foreign_keys FK
                           INNER JOIN sys.foreign_key_columns FKC ON FKC.constraint_object_id=FK.object_id
                           INNER JOIN sys.tables PT ON PT.object_id=FK.parent_object_id
                           INNER JOIN sys.schemas PS ON PS.schema_id=PT.schema_id
                           INNER JOIN sys.columns PC ON PC.object_id=FKC.parent_object_id
                               AND PC.column_id=FKC.parent_column_id
                           INNER JOIN sys.tables RT ON RT.object_id=FK.referenced_object_id
                           INNER JOIN sys.schemas RS ON RS.schema_id=RT.schema_id
                           INNER JOIN sys.columns RC ON RC.object_id=FKC.referenced_object_id
                               AND RC.column_id=FKC.referenced_column_id
                           WHERE FK.parent_object_id=@objectId
                               OR FK.referenced_object_id=@objectId
                           ORDER BY FK.name, FKC.constraint_column_id;
                           """;

        var rows = await QueryAsync(
            sql,
            [new("@objectId", SqlDbType.Int) { Value = objectId }],
            reader => new ForeignKeyRow(
                reader.GetString("foreign_key_name"),
                reader.GetString("parent_schema"),
                reader.GetString("parent_table"),
                reader.GetString("parent_column"),
                reader.GetString("referenced_schema"),
                reader.GetString("referenced_table"),
                reader.GetString("referenced_column"),
                reader.GetInt32("constraint_column_id"),
                reader.GetString("delete_action"),
                reader.GetString("update_action"),
                reader.GetBoolean("is_disabled"),
                reader.GetBoolean("is_not_trusted"),
                reader.GetString("direction")),
            cancellationToken);

        return rows
            .GroupBy(row => row.Name)
            .Select(group =>
            {
                var first = group.First();
                return new
                {
                    name = first.Name,
                    direction = first.Direction,
                    parentTable = new { schema = first.ParentSchema, name = first.ParentTable },
                    parentColumns = group.OrderBy(row => row.Ordinal).Select(row => row.ParentColumn).ToArray(),
                    referencedTable = new { schema = first.ReferencedSchema, name = first.ReferencedTable },
                    referencedColumns = group.OrderBy(row => row.Ordinal).Select(row => row.ReferencedColumn).ToArray(),
                    deleteAction = first.DeleteAction,
                    updateAction = first.UpdateAction,
                    isDisabled = first.IsDisabled,
                    isNotTrusted = first.IsNotTrusted
                };
            })
            .Cast<object>()
            .ToArray();
    }

    private async Task<List<object>> SearchConfigTextTargetAsync(
        TextSearchTargetOptions target,
        IReadOnlyList<string> terms,
        int limit,
        string? usableColumn,
        bool usableOnly,
        CancellationToken cancellationToken)
    {
        var (sql, parameters, columns) = ConfigMatchQuery(target, terms, limit, usableColumn, usableOnly,
            _options.TextSearch.SnippetLength, _options.Limits.LockTimeoutMs);
        var rows = await QueryAsync(
            sql,
            parameters,
            reader => new
            {
                KeyValue = reader.GetNullableString("key_value"),
                NameValue = reader.GetNullableString("name_value"),
                CreatedAt = reader.GetNullableString("created_at_value"),
                UpdatedAt = reader.GetNullableString("updated_at_value"),
                CreatedBy = reader.GetNullableString("created_by_value"),
                UpdatedBy = reader.GetNullableString("updated_by_value"),
                ContentKindValue = reader.GetNullableString("content_kind_value"),
                UsableValue = reader.GetNullableString("usable_value"),
                UsableState = reader.GetNullableInt32("usable_state"),
                LabelValues = BuildTextSearchLabelValues(reader, target.LabelColumns),
                TextLength = reader.GetNullableInt32("text_length"),
                MatchedSnippet = reader.GetNullableString("matched_snippet") ?? string.Empty,
                MatchStart = reader.GetNullableInt32("match_start"),
                Term = terms[reader.GetInt32(reader.GetOrdinal("term_index"))],
                Column = columns[reader.GetInt32(reader.GetOrdinal("column_index"))],
                TextPreview = reader.GetNullableString("text_preview") ?? string.Empty
            },
            cancellationToken);

        return rows
            .Select(row =>
            {
                var matchedSnippet = NormalizeSnippet(row.MatchedSnippet);
                var textSnippet = row.Column.Kind == "text" ? null : NormalizeSnippet(row.TextPreview);

                return new
                {
                    source = $"{target.Schema}.{target.Table}.{target.TextColumn}",
                    profile = target.Profile,
                    schema = target.Schema,
                    table = target.Table,
                    textColumn = target.TextColumn,
                    locator = new
                    {
                        keyColumn = NullIfWhiteSpace(target.KeyColumn),
                        keyValue = row.KeyValue,
                        nameColumn = NullIfWhiteSpace(target.NameColumn),
                        nameValue = row.NameValue,
                        labels = BuildTextSearchLabels(row.LabelValues)
                    },
                    audit = new
                    {
                        createdAtColumn = NullIfWhiteSpace(target.CreatedAtColumn),
                        createdAt = row.CreatedAt,
                        updatedAtColumn = NullIfWhiteSpace(target.UpdatedAtColumn),
                        updatedAt = row.UpdatedAt,
                        createdByColumn = NullIfWhiteSpace(target.CreatedByColumn),
                        createdBy = row.CreatedBy,
                        updatedByColumn = NullIfWhiteSpace(target.UpdatedByColumn),
                        updatedBy = row.UpdatedBy
                    },
                    contentKind = BuildContentKindInfo(
                        target.ContentKind,
                        target.ContentKindColumn,
                        row.ContentKindValue,
                        row.TextPreview),
                    usable = usableColumn is null
                        ? null
                        : new
                        {
                            column = usableColumn,
                            value = row.UsableValue,
                            isUsable = row.UsableState is null
                                ? (bool?)null
                                : row.UsableState == 1
                        },
                    textLength = row.TextLength,
                    matchColumn = row.Column.Column,
                    matchKind = row.Column.Kind,
                    matchedTerm = row.Term,
                    matchStart = row.MatchStart,
                    matchLength = row.Term.Length,
                    matchedSnippet,
                    textSnippet
                };
            })
            .Cast<object>()
            .ToList();
    }

    private async Task<List<T>> QueryAsync<T>(
        string sql,
        IEnumerable<SqlParameter> parameters,
        Func<SqlDataReader, T> map,
        CancellationToken cancellationToken,
        int? commandTimeoutSeconds = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
    {
        try
        {
            await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
            await using var session = sessionContext is null ? null
                : new ReadonlySession(connection, commandTimeoutSeconds ?? _options.Limits.CommandTimeoutSeconds);
            if (session is not null)
            {
                await session.StartAsync(sessionContext, cancellationToken);
            }

            await using var command = CreateCommand(connection, sql, commandTimeoutSeconds);
            command.Transaction = session?.Transaction;
            foreach (var parameter in parameters)
            {
                command.Parameters.Add(parameter);
            }

            var rows = new List<T>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(map(reader));
            }

            return rows;
        }
        catch (SqlMcpException)
        {
            throw;
        }
        catch (SqlException ex) when (ex.Number == -2)
        {
            throw new SqlMcpException(ErrorCodes.SqlTimeout, "SQL command timed out.", ex.Message,
                SqlServerToolService.BuildSqlErrorHint(ErrorCodes.SqlTimeout), ex, ex.Number, ex.LineNumber,
                SqlServerToolService.BuildSqlErrorSuggestions(ErrorCodes.SqlTimeout, _options.Limits.MaxCommandTimeoutSeconds));
        }
        catch (SqlException ex) when (ex.Number == 1222)
        {
            throw new SqlMcpException(ErrorCodes.SqlLockTimeout, "SQL lock timeout.", ex.Message, null, ex);
        }
        catch (SqlException ex)
        {
            var errorCode = SqlServerToolService.ClassifySqlError(ex.Number);
            throw new SqlMcpException(
                errorCode,
                ex.Message,
                ex.Message,
                null,
                ex,
                ex.Number,
                ex.LineNumber);
        }
    }

    internal SqlCommand CreateCommand(SqlConnection connection, string sql, int? commandTimeoutSeconds = null)
    {
        return new SqlCommand(sql, connection)
        {
            CommandTimeout = commandTimeoutSeconds ?? _options.Limits.CommandTimeoutSeconds
        };
    }

    private static SqlParameter CreateSqlParameter(UserSqlParameterSpec spec)
    {
        var parameter = new SqlParameter(spec.Name, spec.DbType)
        {
            Value = spec.Value ?? DBNull.Value
        };

        if (spec.Size is not null)
        {
            parameter.Size = spec.Size.Value;
        }

        if (spec.DbType == SqlDbType.Decimal)
        {
            parameter.Precision = 38;
            parameter.Scale = 10;
        }

        return parameter;
    }

    private async Task<ModuleDefinitionInfo> GetModuleDefinitionCoreAsync(
        string schema,
        string name,
        CancellationToken cancellationToken)
    {
        const string sql = """
                           SELECT TOP 1
                               schema_name=S.name,
                               object_name=O.name,
                               object_type=O.type,
                               object_type_desc=O.type_desc,
                               create_date=O.create_date,
                               modify_date=O.modify_date,
                               has_view_definition=HAS_PERMS_BY_NAME(
                                   QUOTENAME(S.name) + N'.' + QUOTENAME(O.name),
                                   N'OBJECT',
                                   N'VIEW DEFINITION'),
                               is_encrypted=CONVERT(INT, OBJECTPROPERTYEX(O.object_id, N'IsEncrypted')),
                               definition=OBJECT_DEFINITION(O.object_id)
                           FROM sys.objects O
                           INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                           WHERE S.name=@schema
                               AND O.name=@name
                               AND O.type IN (N'V', N'P', N'PC', N'FN', N'IF', N'TF', N'TR');
                           """;

        var rows = await QueryAsync(
            sql,
            [
                new("@schema", SqlDbType.NVarChar, 128) { Value = schema },
                new("@name", SqlDbType.NVarChar, 128) { Value = name }
            ],
            reader => new ModuleDefinitionInfo(
                reader.GetString("schema_name"),
                reader.GetString("object_name"),
                ObjectTypeMapper.ToPublicType(reader.GetString("object_type")),
                reader.GetString("object_type_desc"),
                reader.GetDateTime("create_date"),
                reader.GetDateTime("modify_date"),
                ReadNullablePermission(reader.GetNullableInt32("has_view_definition")),
                ReadNullablePermission(reader.GetNullableInt32("is_encrypted")),
                reader.GetNullableString("definition") ?? string.Empty),
            cancellationToken);

        var module = rows.SingleOrDefault();
        if (module is null)
        {
            throw new SqlMcpException(ErrorCodes.ObjectNotFound, $"Module '{schema}.{name}' was not found.");
        }

        if (string.IsNullOrWhiteSpace(module.Definition))
        {
            throw BuildModuleDefinitionUnavailableException(
                module.Schema,
                module.Name,
                module.HasViewDefinition,
                module.IsEncrypted);
        }

        return module;
    }

    internal static SqlMcpException BuildModuleDefinitionUnavailableException(
        string schema,
        string name,
        bool? hasViewDefinition,
        bool? isEncrypted)
    {
        var qualifiedName = $"{schema}.{name}";
        if (hasViewDefinition is false)
        {
            return new SqlMcpException(
                ErrorCodes.ViewDefinitionPermissionRequired,
                $"Definition for '{qualifiedName}' is not available because the database user lacks effective VIEW DEFINITION permission.",
                "OBJECT_DEFINITION returned NULL and object-level HAS_PERMS_BY_NAME for VIEW DEFINITION returned 0.",
                "Ask an authorized database administrator to grant VIEW DEFINITION on the target object, schema, or database to the mapped database user. The MCP does not execute GRANT statements.");
        }

        var permissionDetail = hasViewDefinition is true
            ? "object-level HAS_PERMS_BY_NAME for VIEW DEFINITION returned 1"
            : "effective object-level VIEW DEFINITION permission could not be determined";
        var encryptionDetail = isEncrypted switch
        {
            true => "OBJECTPROPERTYEX reports that the module is encrypted",
            false => "OBJECTPROPERTYEX reports that the module is not encrypted",
            _ => "the module encryption state could not be determined"
        };
        var hint = isEncrypted switch
        {
            true => "SQL Server reports that the module is encrypted. Compare it with controlled source control or the approved deployment artifact; granting VIEW DEFINITION will not expose encrypted text.",
            false => "SQL Server reports that the module is not encrypted, but its definition is otherwise unavailable. Compare it with controlled source control or the approved deployment artifact.",
            _ => "The module may be encrypted or otherwise unavailable. Compare it with controlled source control or the approved deployment artifact; do not assume that granting VIEW DEFINITION will expose the text."
        };

        return new SqlMcpException(
            ErrorCodes.ModuleDefinitionNotAvailable,
            $"Definition for '{qualifiedName}' is unavailable; missing VIEW DEFINITION permission was not established.",
            $"OBJECT_DEFINITION returned NULL; {permissionDetail}; {encryptionDetail}.",
            hint);
    }

    private static FileInfo GetReadableCompareFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "filePath is required.");
        }

        if (!Path.IsPathFullyQualified(filePath))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "filePath must be an absolute path.",
                filePath,
                "Pass the full local path to the .sql file.");
        }

        var file = new FileInfo(filePath);
        if (!file.Exists)
        {
            throw new SqlMcpException(ErrorCodes.LocalMissing, "Local compare file was not found.", file.FullName);
        }

        if (file.Length > MaxCompareFileBytes)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Local compare file is too large.",
                $"{file.FullName} is {file.Length} bytes; max is {MaxCompareFileBytes} bytes.",
                "Pass a smaller SQL file.");
        }

        return file;
    }

    private static DirectoryInfo GetReadableCompareRoot(string? root)
    {
        var effectiveRoot = string.IsNullOrWhiteSpace(root)
            ? Directory.GetCurrentDirectory()
            : root.Trim();
        var fullPath = Path.GetFullPath(effectiveRoot);
        var directory = new DirectoryInfo(fullPath);
        if (!directory.Exists)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Repository root was not found.",
                fullPath,
                "Pass an existing local repository or folder path in root.");
        }

        return directory;
    }

    private async Task<ModuleFileComparisonResult> BuildModuleFileComparisonAsync(
        ModuleDefinitionInfo module,
        FileInfo file,
        DiffOutputOptions diffOptions,
        CancellationToken cancellationToken)
    {
        var fileText = (await SqlFileTextDecoder.ReadSqlFileAsync(file.FullName, cancellationToken, MaxCompareFileBytes)).Text;
        var dbNormalized = NormalizeTextForComparison(module.Definition);
        var fileNormalized = NormalizeTextForComparison(fileText);
        var dbSqlNormalized = NormalizeSqlModuleTextForComparison(module.Definition);
        var fileSqlNormalized = NormalizeSqlModuleTextForComparison(fileText);
        var databaseTokensWithComments = NormalizeSqlModuleTokens(module.Definition, includeComments: true);
        var fileTokensWithComments = NormalizeSqlModuleTokens(fileText, includeComments: true);
        var databaseSemanticTokens = NormalizeSqlModuleTokens(module.Definition, includeComments: false);
        var fileSemanticTokens = NormalizeSqlModuleTokens(fileText, includeComments: false);
        var diff = BuildLineDiff(module.Definition, fileText, diffOptions);
        var exactMatch = string.Equals(module.Definition, fileText, StringComparison.Ordinal);
        var normalizedMatch = string.Equals(dbNormalized, fileNormalized, StringComparison.Ordinal);
        var bodyMatch = string.Equals(dbSqlNormalized, fileSqlNormalized, StringComparison.Ordinal);
        var formatAndCommentMatch = string.Equals(
            databaseTokensWithComments,
            fileTokensWithComments,
            StringComparison.Ordinal);
        var semanticMatch = string.Equals(
            databaseSemanticTokens,
            fileSemanticTokens,
            StringComparison.Ordinal);
        var sqlNormalizedMatch = bodyMatch;
        var differenceKind = ClassifyModuleFileDifference(
            exactMatch,
            bodyMatch,
            semanticMatch,
            formatAndCommentMatch);
        var deploymentRisk = BuildModuleDeploymentRisk(
            module.Definition,
            fileText,
            differenceKind,
            diff);
        var ignoredWrapperDifferences = DetectIgnoredWrapperDifferences(module.Definition, fileText);
        var firstBodyDifference = FindFirstBodyDifference(module.Definition, fileText);
        var changedLineSummary = BuildChangedLineSummary(diff);
        var summary = BuildModuleFileComparisonSummary(
            file,
            diff,
            changedLineSummary,
            exactMatch,
            normalizedMatch,
            bodyMatch,
            semanticMatch,
            differenceKind,
            firstBodyDifference);
        var nextActions = BuildModuleCompareNextActions(firstBodyDifference, diff);

        return new ModuleFileComparisonResult(
            module.Schema,
            module.Name,
            module.Type,
            module.TypeDesc,
            new ModuleCompareDatabaseInfo(
                module.CreateDate,
                module.ModifyDate,
                module.Definition.Length,
                SplitDefinitionLines(module.Definition).Length,
                ComputeSha256Hex(module.Definition),
                ComputeSha256Hex(dbNormalized),
                ComputeSha256Hex(dbSqlNormalized)),
            new ModuleCompareFileInfo(
                file.FullName,
                file.Length,
                file.LastWriteTime,
                fileText.Length,
                SplitDefinitionLines(fileText).Length,
                ComputeSha256Hex(fileText),
                ComputeSha256Hex(fileNormalized),
                ComputeSha256Hex(fileSqlNormalized)),
            exactMatch,
            normalizedMatch,
            sqlNormalizedMatch,
            bodyMatch,
            semanticMatch,
            differenceKind,
            deploymentRisk,
            ignoredWrapperDifferences,
            firstBodyDifference,
            changedLineSummary,
            summary,
            diff,
            nextActions);
    }

    internal static ModuleSqlFileDiscovery FindModuleSqlFileDiscovery(
        string? root,
        string schema,
        string name,
        string[]? patterns,
        string[]? excludePatterns,
        int? maxCandidates)
    {
        var directory = GetReadableCompareRoot(root);
        var effectivePatterns = NormalizeRepoComparePatterns(patterns);
        var effectiveExcludePatterns = NormalizeRepoComparePatterns(excludePatterns, []);
        var effectiveMaxCandidates = Math.Clamp(maxCandidates ?? DefaultRepoCompareCandidateLimit, 1, MaxRepoCompareCandidateLimit);
        var candidates = new List<ModuleSqlFileCandidate>();
        var scannedFileCount = 0;
        var searchTruncated = false;

        foreach (var file in EnumerateSqlFiles(directory))
        {
            if (scannedFileCount >= MaxRepoCompareFilesScanned)
            {
                searchTruncated = true;
                break;
            }

            scannedFileCount++;
            var relativePath = Path.GetRelativePath(directory.FullName, file.FullName).Replace('\\', '/');
            if (!MatchesRepoComparePatterns(relativePath, file.Name, effectivePatterns))
            {
                continue;
            }

            if (effectiveExcludePatterns.Length > 0
                && MatchesRepoComparePatterns(relativePath, file.Name, effectiveExcludePatterns))
            {
                continue;
            }

            var candidate = BuildModuleSqlFileCandidate(directory, file, relativePath, schema, name);
            if (candidate.Score > 0)
            {
                candidates.Add(candidate);
            }
        }

        var orderedCandidates = candidates
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.RelativePath.Length)
            .ThenBy(candidate => candidate.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var visibleCandidates = orderedCandidates.Take(effectiveMaxCandidates).ToArray();
        var topScore = orderedCandidates.FirstOrDefault()?.Score;
        var topScoreCount = topScore is null
            ? 0
            : orderedCandidates.Count(candidate => candidate.Score == topScore.Value);
        var selectedCandidate = topScoreCount == 1
            ? orderedCandidates[0]
            : null;
        var ambiguous = orderedCandidates.Length > 0 && selectedCandidate is null;
        var hint = BuildRepoCompareDiscoveryHint(orderedCandidates.Length, ambiguous, searchTruncated);

        return new ModuleSqlFileDiscovery(
            directory.FullName,
            effectivePatterns,
            effectiveExcludePatterns,
            scannedFileCount,
            searchTruncated,
            orderedCandidates.Length,
            orderedCandidates.Length > effectiveMaxCandidates,
            visibleCandidates,
            selectedCandidate,
            ambiguous,
            BuildRepoCompareSuggestedPatterns(visibleCandidates),
            hint);
    }

    internal static string[] MergeRepoCompareExcludePatterns(string[] configuredPatterns, string[]? requestedPatterns)
    {
        return NormalizeRepoComparePatterns(
            configuredPatterns.Concat(requestedPatterns ?? []).ToArray(),
            []);
    }

    private static string[] NormalizeRepoComparePatterns(string[]? patterns)
    {
        return NormalizeRepoComparePatterns(patterns, DefaultRepoComparePatterns);
    }

    private static string[] NormalizeRepoComparePatterns(string[]? patterns, string[] fallback)
    {
        var normalized = patterns?
            .Select(pattern => pattern?.Trim().Replace('\\', '/'))
            .Where(pattern => !string.IsNullOrWhiteSpace(pattern))
            .Select(pattern => pattern!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return normalized is { Length: > 0 }
            ? normalized
            : fallback;
    }

    private static DiffOutputOptions BuildDiffOutputOptions(
        int? contextLines,
        string? diffMode,
        int? maxHunks,
        int? maxDiffLinesPerSide)
    {
        var mode = string.IsNullOrWhiteSpace(diffMode)
            ? "compact"
            : diffMode.Trim().ToLowerInvariant();
        if (mode is not ("summary" or "compact" or "full"))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Invalid diffMode.",
                diffMode,
                "Use diffMode 'summary', 'compact', or 'full'.");
        }

        var defaultMaxHunks = mode == "full" ? MaxConfiguredDiffHunks : DefaultCompactDiffHunks;
        var defaultMaxLines = mode == "full" ? MaxConfiguredDiffLinesPerSide : DefaultCompactDiffLinesPerSide;
        var effectiveMaxHunks = Math.Clamp(maxHunks ?? defaultMaxHunks, 1, MaxConfiguredDiffHunks);
        var effectiveMaxLines = Math.Clamp(maxDiffLinesPerSide ?? defaultMaxLines, 0, MaxConfiguredDiffLinesPerSide);
        var includeLines = mode != "summary" && effectiveMaxLines > 0;

        return new DiffOutputOptions(
            mode,
            Math.Clamp(contextLines ?? 5, 0, MaxModuleContextLines),
            effectiveMaxHunks,
            effectiveMaxLines,
            includeLines);
    }

    private static string[] BuildRepoCompareSuggestedPatterns(ModuleSqlFileCandidate[] candidates)
    {
        return candidates
            .Select(candidate => Path.GetDirectoryName(candidate.RelativePath)?.Replace('\\', '/'))
            .Where(directory => !string.IsNullOrWhiteSpace(directory))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .Select(directory => $"{directory}/**/*.sql")
            .ToArray();
    }

    internal static ModuleChangedLineSummary BuildChangedLineSummary(ModuleFileDiff diff)
    {
        return new ModuleChangedLineSummary(
            diff.DatabaseChangedLineCount,
            diff.FileChangedLineCount,
            diff.Hunks.Sum(hunk => hunk.DatabaseLines.Length + hunk.FileLines.Length));
    }

    internal static ModuleDeploymentRisk BuildModuleDeploymentRisk(
        string databaseDefinition,
        string fileText,
        string differenceKind,
        ModuleFileDiff diff)
    {
        if (!differenceKind.Equals("body_changed", StringComparison.OrdinalIgnoreCase))
        {
            return new ModuleDeploymentRisk(
                "none",
                false,
                [],
                "No SQL body drift was detected.",
                diff.TotalHunkCount,
                diff.ReturnedHunkCount,
                diff.OmittedHunkCount,
                EmptyIdentifierSummary(),
                EmptyIdentifierSummary(),
                EmptyIdentifierSummary());
        }

        var databaseLines = SplitDefinitionLines(databaseDefinition);
        var fileLines = SplitDefinitionLines(fileText);
        var segments = BuildDiffChangeSegments(databaseLines, fileLines);
        var targetIdentifiers = ExtractChangedIdentifiers(databaseLines, segments, databaseSide: true);
        var localIdentifiers = ExtractChangedIdentifiers(fileLines, segments, databaseSide: false);
        var affectedIdentifiers = targetIdentifiers
            .Concat(localIdentifiers)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var targetOnlyIdentifiers = targetIdentifiers
            .Except(localIdentifiers, StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var localOnlyIdentifiers = localIdentifiers
            .Except(targetIdentifiers, StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var potentialRegression = diff.DatabaseChangedLineCount > 0;

        return new ModuleDeploymentRisk(
            "high",
            potentialRegression,
            potentialRegression
                ? ["TARGET_BODY_DRIFT", "TARGET_LOGIC_MAY_BE_OVERWRITTEN"]
                : ["LOCAL_BODY_DRIFT"],
            potentialRegression
                ? "The target contains changed body text that is not identical to the local file. Deploying the local file may overwrite target-only production logic; review every hunk before deployment."
                : "The local SQL body differs from the target and requires review before deployment.",
            diff.TotalHunkCount,
            diff.ReturnedHunkCount,
            diff.OmittedHunkCount,
            BuildIdentifierSummary(affectedIdentifiers),
            BuildIdentifierSummary(targetOnlyIdentifiers),
            BuildIdentifierSummary(localOnlyIdentifiers));
    }

    private static ModuleRiskIdentifierSummary EmptyIdentifierSummary() => new(0, 0, 0, []);

    private static ModuleRiskIdentifierSummary BuildIdentifierSummary(string[] identifiers)
    {
        const int maxReturnedIdentifiers = 200;
        var returned = identifiers.Take(maxReturnedIdentifiers).ToArray();
        return new ModuleRiskIdentifierSummary(
            identifiers.Length,
            returned.Length,
            identifiers.Length - returned.Length,
            returned);
    }

    private static string[] ExtractChangedIdentifiers(
        string[] lines,
        IReadOnlyList<DiffChangeSegment> segments,
        bool databaseSide)
    {
        var identifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in segments)
        {
            var startIndex = databaseSide ? segment.DatabaseStartIndex : segment.FileStartIndex;
            var endIndex = databaseSide ? segment.DatabaseEndIndex : segment.FileEndIndex;
            if (endIndex < startIndex)
            {
                continue;
            }

            for (var index = Math.Max(0, startIndex); index <= endIndex && index < lines.Length; index++)
            {
                foreach (Match match in SqlIdentifierCandidateRegex.Matches(lines[index]))
                {
                    var value = match.Value;
                    if (value.StartsWith('[') && value.EndsWith(']'))
                    {
                        value = value[1..^1].Replace("]]", "]", StringComparison.Ordinal);
                    }

                    if (value.Length > 0 && !SqlIdentifierKeywords.Contains(value))
                    {
                        identifiers.Add(value);
                    }
                }
            }
        }

        return identifiers.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static string[] BuildModuleCompareNextActions(ModuleBodyDifference? firstBodyDifference, ModuleFileDiff diff)
    {
        var nextActions = new List<string>();
        if (firstBodyDifference is not null)
        {
            nextActions.Add(
                $"Inspect first SQL body difference at database line {FormatNullableInt(firstBodyDifference.DatabaseLine)} and local file line {FormatNullableInt(firstBodyDifference.FileLine)}.");
        }

        nextActions.AddRange(ModuleCompareNextActions);
        if (!diff.Equal && diff.Mode == "summary")
        {
            nextActions.Add("Use diffMode=compact to include surrounding line text for changed hunks.");
        }

        return nextActions.ToArray();
    }

    internal static string ClassifyModuleFileDifference(
        bool exactMatch,
        bool bodyMatch,
        bool semanticMatch,
        bool formatAndCommentMatch)
    {
        if (exactMatch)
        {
            return "exact_match";
        }

        if (bodyMatch)
        {
            return "wrapper_only";
        }

        if (semanticMatch && formatAndCommentMatch)
        {
            return "format_only";
        }

        if (semanticMatch)
        {
            return "comment_only";
        }

        return "body_changed";
    }

    private static string[] DetectIgnoredWrapperDifferences(string databaseDefinition, string fileText)
    {
        var differences = new List<string>();
        var databaseLines = SplitDefinitionLines(databaseDefinition);
        var fileLines = SplitDefinitionLines(fileText);

        if (databaseLines.Any(line => SqlSessionSetRegex.IsMatch(line))
            || fileLines.Any(line => SqlSessionSetRegex.IsMatch(line)))
        {
            differences.Add("session_set_options");
        }

        if (databaseLines.Any(line => SqlBatchSeparatorRegex.IsMatch(line))
            || fileLines.Any(line => SqlBatchSeparatorRegex.IsMatch(line)))
        {
            differences.Add("batch_separator_go");
        }

        var databaseCreate = databaseLines.FirstOrDefault(line => SqlModuleCreateRegex.IsMatch(line));
        var fileCreate = fileLines.FirstOrDefault(line => SqlModuleCreateRegex.IsMatch(line));
        if (databaseCreate is not null
            && fileCreate is not null
            && !string.Equals(databaseCreate.Trim(), fileCreate.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                NormalizeSqlModuleTextForComparison(databaseCreate),
                NormalizeSqlModuleTextForComparison(fileCreate),
                StringComparison.Ordinal))
        {
            differences.Add("create_or_alter_keyword");
        }

        return differences.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string BuildModuleFileComparisonSummary(
        FileInfo file,
        ModuleFileDiff diff,
        ModuleChangedLineSummary changedLineSummary,
        bool exactMatch,
        bool normalizedMatch,
        bool bodyMatch,
        bool semanticMatch,
        string differenceKind,
        ModuleBodyDifference? firstBodyDifference)
    {
        var truncatedText = diff.Truncated ? "truncated" : "not truncated";
        var firstBodyText = firstBodyDifference is null
            ? "firstBodyDifference=none"
            : $"firstBodyDifference=body:{firstBodyDifference.BodyLine},db:{FormatNullableInt(firstBodyDifference.DatabaseLine)},file:{FormatNullableInt(firstBodyDifference.FileLine)}";
        return $"{differenceKind}; selected {file.Name}; exactMatch={FormatBool(exactMatch)}; normalizedMatch={FormatBool(normalizedMatch)}; bodyMatch={FormatBool(bodyMatch)}; semanticMatch={FormatBool(semanticMatch)}; hunks=total:{diff.TotalHunkCount},returned:{diff.ReturnedHunkCount},omitted:{diff.OmittedHunkCount}; changedLines=db:{changedLineSummary.Database},file:{changedLineSummary.File}; returnedDiffLines={changedLineSummary.Returned}; {firstBodyText}; {truncatedText}";
    }

    private static string FormatBool(bool value)
    {
        return value ? "true" : "false";
    }

    private static string FormatNullableInt(int? value)
    {
        return value?.ToString(CultureInfo.InvariantCulture) ?? "none";
    }

    private static IEnumerable<FileInfo> EnumerateSqlFiles(DirectoryInfo root)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var child in SafeEnumerateDirectories(directory))
            {
                if (!RepoCompareSkippedDirectoryNames.Contains(child.Name))
                {
                    pending.Push(child);
                }
            }

            foreach (var file in SafeEnumerateFiles(directory))
            {
                yield return file;
            }
        }
    }

    private static DirectoryInfo[] SafeEnumerateDirectories(DirectoryInfo directory)
    {
        try
        {
            return directory.EnumerateDirectories().ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static FileInfo[] SafeEnumerateFiles(DirectoryInfo directory)
    {
        try
        {
            return directory.EnumerateFiles("*.sql").ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool MatchesRepoComparePatterns(string relativePath, string fileName, string[] patterns)
    {
        return patterns.Any(pattern =>
            GlobMatches(relativePath, pattern)
            || (!pattern.Contains('/', StringComparison.Ordinal) && GlobMatches(fileName, pattern)));
    }

    private static bool GlobMatches(string value, string pattern)
    {
        var normalizedPattern = pattern.Replace('\\', '/');
        return Regex.IsMatch(value, GlobToRegex(normalizedPattern), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
               || (normalizedPattern.StartsWith("**/", StringComparison.Ordinal)
                   && Regex.IsMatch(value, GlobToRegex(normalizedPattern[3..]), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
    }

    private static string GlobToRegex(string pattern)
    {
        var builder = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var current = pattern[i];
            if (current == '*')
            {
                if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    builder.Append(".*");
                    i++;
                }
                else
                {
                    builder.Append("[^/]*");
                }
            }
            else if (current == '?')
            {
                builder.Append("[^/]");
            }
            else
            {
                builder.Append(Regex.Escape(current.ToString()));
            }
        }

        builder.Append('$');
        return builder.ToString();
    }

    private static ModuleSqlFileCandidate BuildModuleSqlFileCandidate(
        DirectoryInfo root,
        FileInfo file,
        string relativePath,
        string schema,
        string name)
    {
        var fileNameWithoutExtension = Path.GetFileNameWithoutExtension(file.Name);
        var schemaDotName = $"{schema}.{name}";
        var schemaUnderscoreName = $"{schema}_{name}";
        var reasons = new List<string>();
        var score = 0;

        if (fileNameWithoutExtension.Equals(schemaDotName, StringComparison.OrdinalIgnoreCase))
        {
            score += 160;
            reasons.Add("schema-qualified file name");
        }

        if (fileNameWithoutExtension.Equals(schemaUnderscoreName, StringComparison.OrdinalIgnoreCase))
        {
            score += 150;
            reasons.Add("schema-qualified underscore file name");
        }

        if (fileNameWithoutExtension.Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            score += 140;
            reasons.Add("exact object file name");
        }

        if (fileNameWithoutExtension.EndsWith($".{name}", StringComparison.OrdinalIgnoreCase)
            || fileNameWithoutExtension.EndsWith($"_{name}", StringComparison.OrdinalIgnoreCase))
        {
            score += 90;
            reasons.Add("file name suffix matches object name");
        }

        if (fileNameWithoutExtension.Contains(name, StringComparison.OrdinalIgnoreCase))
        {
            score += 60;
            reasons.Add("file name contains object name");
        }

        if (relativePath.Contains(schemaDotName, StringComparison.OrdinalIgnoreCase))
        {
            score += 40;
            reasons.Add("relative path contains schema.object");
        }

        var pathParts = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (pathParts.Any(part => part.Equals(schema, StringComparison.OrdinalIgnoreCase)))
        {
            score += 20;
            reasons.Add("path contains schema folder");
        }

        if (pathParts.Any(part => part.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            score += 20;
            reasons.Add("path contains object folder");
        }

        return new ModuleSqlFileCandidate(
            file.FullName,
            relativePath,
            file.Name,
            file.Length,
            file.LastWriteTime,
            score,
            reasons.ToArray());
    }

    private static string? BuildRepoCompareDiscoveryHint(int candidateCount, bool ambiguous, bool searchTruncated)
    {
        if (candidateCount == 0)
        {
            return searchTruncated
                ? "No matching .sql file was found before the scan cap. Pass a narrower root or patterns."
                : "No matching .sql file was found. Pass filePath to compare_local_to_db, or pass root/patterns to narrow repository discovery.";
        }

        if (ambiguous)
        {
            return "Multiple top-ranked .sql candidates were found. Pass filePath to compare_local_to_db, or narrow root/patterns.";
        }

        return searchTruncated
            ? "A matching file was selected before the scan cap. Narrow root/patterns if this repository is very large."
            : null;
    }

    private object? ReadValue(DbDataReader reader, int ordinal, QueryValueTruncationInfo truncation)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        var dataType = reader.GetDataTypeName(ordinal);
        if (dataType.Contains("binary", StringComparison.OrdinalIgnoreCase)
            || dataType.Equals("image", StringComparison.OrdinalIgnoreCase))
        {
            var length = reader.GetBytes(ordinal, 0, null, 0, 0);
            return $"<binary length={length}>";
        }

        var value = reader.GetValue(ordinal);
        return value switch
        {
            string text => TruncateText(text, reader.GetName(ordinal), truncation),
            DateTime dateTime => dateTime.ToString("O"),
            DateTimeOffset dateTimeOffset => dateTimeOffset.ToString("O"),
            TimeSpan timeSpan => timeSpan.ToString(),
            Guid guid => guid.ToString(),
            _ => value
        };
    }

    private string TruncateText(string text, string columnName, QueryValueTruncationInfo truncation)
    {
        if (text.Length <= _options.Limits.MaxTextLength)
        {
            return text;
        }

        truncation.TextValuesTruncated++;
        truncation.ColumnsWithTruncatedText.Add(columnName);
        return QueryResultShape.TruncateText(text, _options.Limits.MaxTextLength);
    }

    internal void EnsureQueryResultBudget(object result, string? hint = null)
    {
        // Reserve room for the final elapsed-time/timestamp context, which is added after this check.
        if (JsonResponse.GetSuccessPayloadLengthBytes(result, _options, _connectionFactory.CachedUserName, database: _connectionFactory.CurrentDatabase) + 256
            > _options.Limits.MaxResultMb * 1024L * 1024L)
        {
            throw new SqlMcpException(ErrorCodes.ResultTooLarge, "Serialized query response exceeded maxResultMb.",
                hint: hint ?? "Reduce selected columns, shorten aliases, add filters, or lower maxRows; JSON structure and escaping count toward the limit.");
        }
    }

    private static long EstimateBytes(object? value)
    {
        if (value is null)
        {
            return 4;
        }

        return Encoding.UTF8.GetByteCount(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
    }

    private static long? GetNullableInt64(SqlDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal)
            ? null
            : Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    private static decimal? GetNullableDecimal(SqlDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal)
            ? null
            : Convert.ToDecimal(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    private static IReadOnlyList<string> SplitKeyword(string keyword)
    {
        return keyword
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(term => term.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToArray();
    }

    internal static int? GetModuleDefinitionEffectiveLimit(string reason, int maxRows)
    {
        return string.Equals(reason, "full", StringComparison.OrdinalIgnoreCase)
            ? null
            : Math.Clamp(maxRows, 1, 5000);
    }

    internal static ModuleDefinitionSlice BuildModuleDefinitionSlice(
        string definition,
        string? keyword,
        int? startLine,
        int? endLine,
        int? contextLines,
        int maxLines,
        bool includeLineNumbers = false)
    {
        return BuildModuleDefinitionSlice(
            definition,
            keyword,
            null,
            startLine,
            endLine,
            contextLines,
            null,
            null,
            null,
            null,
            true,
            maxLines,
            includeLineNumbers);
    }

    internal static ModuleDefinitionSlice BuildModuleDefinitionSlice(
        string definition,
        string? keyword,
        string[]? keywords,
        int? startLine,
        int? endLine,
        int? contextLines,
        int? beforeLines,
        int? afterLines,
        int? maxMatches,
        int? occurrence,
        bool collapseOverlaps,
        int maxLines,
        bool includeLineNumbers = false)
    {
        var lines = SplitDefinitionLines(definition);
        var totalLines = lines.Length;
        const int keywordLimit = 20;
        var searchTerms = new[] { keyword }
            .Concat(keywords ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(keywordLimit + 1)
            .ToArray();
        var keywordsTruncated = searchTerms.Length > keywordLimit;
        if (keywordsTruncated)
            searchTerms = searchTerms[..keywordLimit];
        var hasLineRange = startLine.HasValue || endLine.HasValue;
        var effectiveMaxLines = Math.Clamp(maxLines, 1, 5000);
        var effectiveContextLines = Math.Clamp(contextLines ?? DefaultModuleContextLines, 0, MaxModuleContextLines);
        var effectiveBeforeLines = Math.Clamp(beforeLines ?? effectiveContextLines, 0, MaxModuleContextLines);
        var effectiveAfterLines = Math.Clamp(afterLines ?? effectiveContextLines, 0, MaxModuleContextLines);
        var effectiveMaxMatches = Math.Clamp(maxMatches ?? 100, 1, 1000);
        ValidateModuleSelection(false, keyword, keywords, startLine, endLine, occurrence);

        ModuleDefinitionSlice slice;
        int? totalMatchingLines = null;
        if (hasLineRange)
        {
            var start = startLine ?? 1;
            var end = endLine ?? totalLines;
            if (start > totalLines)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "Module definition line range starts after the final line.",
                    $"lineCount={totalLines}, startLine={start}",
                    "Use a startLine within the returned lineCount.");
            }

            end = Math.Min(end, totalLines);
            slice = BuildSlice(
                lines,
                [(start, end)],
                searchTerms,
                totalLines,
                "line_range",
                effectiveContextLines,
                effectiveMaxLines,
                true,
                includeLineNumbers);
        }
        else if (searchTerms.Length > 0)
        {
            var matchingLines = new List<int>();
            for (var i = 0; i < lines.Length; i++)
            {
                if (searchTerms.Any(term => lines[i].Contains(term, StringComparison.OrdinalIgnoreCase)))
                {
                    matchingLines.Add(i + 1);
                }
            }

            totalMatchingLines = matchingLines.Count;
            var selectedMatches = occurrence.HasValue
                ? matchingLines.Skip(occurrence.Value - 1).Take(1).ToArray()
                : matchingLines.Take(effectiveMaxMatches).ToArray();
            var ranges = selectedMatches
                .Select(lineNumber => (
                    Math.Max(1, lineNumber - effectiveBeforeLines),
                    Math.Min(totalLines, lineNumber + effectiveAfterLines)))
                .ToArray();

            slice = BuildSlice(
                lines,
                ranges,
                searchTerms,
                totalLines,
                searchTerms.Length == 1 ? "keyword" : "keywords",
                effectiveContextLines,
                effectiveMaxLines,
                collapseOverlaps,
                includeLineNumbers);
        }
        else
        {
            slice = BuildSlice(
                lines,
                [(1, totalLines)],
                [],
                totalLines,
                "full",
                effectiveContextLines,
                totalLines,
                true,
                includeLineNumbers);
        }

        // occurrence selects one hit from the entire scan, independently of maxMatches.
        var matchesTruncated = !occurrence.HasValue && totalMatchingLines > effectiveMaxMatches;
        return slice with
        {
            Keywords = searchTerms,
            KeywordsTruncated = keywordsTruncated,
            BeforeLines = effectiveBeforeLines,
            AfterLines = effectiveAfterLines,
            MaxMatches = totalMatchingLines.HasValue && !occurrence.HasValue ? effectiveMaxMatches : null,
            TotalMatchingLines = totalMatchingLines,
            MatchesTruncated = matchesTruncated,
            Truncated = slice.Truncated || keywordsTruncated || matchesTruncated
        };
    }

    private static ModuleDefinitionSlice BuildSlice(
        string[] allLines,
        IReadOnlyList<(int Start, int End)> ranges,
        IReadOnlyList<string> keywords,
        int totalLines,
        string reason,
        int contextLines,
        int maxLines,
        bool collapseOverlaps,
        bool includeLineNumbers)
    {
        var effectiveRanges = collapseOverlaps
            ? MergeLineRanges(ranges)
            : ranges.OrderBy(range => range.Start).ThenBy(range => range.End).ToArray();
        var slices = new List<ModuleDefinitionSliceSegment>();
        var matchedLines = new List<int>();
        var outputParts = new List<string>();
        var selectedLineCount = 0;
        int? firstLine = null;
        int? lastLine = null;
        var truncated = false;
        ModuleDefinitionSliceSegment? previousSlice = null;

        foreach (var range in effectiveRanges)
        {
            var segmentLines = new List<string>();
            int? segStart = null;
            int? segEnd = null;
            for (var lineNumber = range.Start; lineNumber <= range.End; lineNumber++)
            {
                if (selectedLineCount >= maxLines)
                {
                    truncated = true;
                    break;
                }

                var text = allLines[lineNumber - 1];
                selectedLineCount++;
                firstLine = firstLine.HasValue ? Math.Min(firstLine.Value, lineNumber) : lineNumber;
                lastLine = lastLine.HasValue ? Math.Max(lastLine.Value, lineNumber) : lineNumber;
                segStart ??= lineNumber;
                segEnd = lineNumber;
                segmentLines.Add(includeLineNumbers ? $"{lineNumber}: {text}" : text);

                if (keywords.Any(keyword => text.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
                {
                    matchedLines.Add(lineNumber);
                }
            }

            if (segmentLines.Count > 0)
            {
                var segment = new ModuleDefinitionSliceSegment(segStart!.Value, segEnd!.Value, segmentLines.Count);
                if (previousSlice is not null)
                {
                    var separator = segment.StartLine > previousSlice.EndLine + 1
                        ? $"-- ... omitted lines {previousSlice.EndLine + 1}-{segment.StartLine - 1} ..."
                        : $"-- ... next selected slice starts at line {segment.StartLine} ...";
                    outputParts.Add(separator);
                }

                outputParts.Add(string.Join(Environment.NewLine, segmentLines));
                slices.Add(segment);
                previousSlice = segment;
            }

            if (truncated)
            {
                break;
            }
        }

        var isPartial = reason != "full" || truncated;
        var returnedDefinition = outputParts.Count == 0
            ? string.Empty
            : string.Join(Environment.NewLine, outputParts);
        return new ModuleDefinitionSlice(
            returnedDefinition,
            totalLines,
            firstLine,
            lastLine,
            selectedLineCount,
            isPartial,
            truncated,
            reason,
            contextLines,
            matchedLines.Distinct().ToArray(),
            isPartial ? slices.ToArray() : []);
    }

    private static IReadOnlyList<(int Start, int End)> MergeLineRanges(IReadOnlyList<(int Start, int End)> ranges)
    {
        if (ranges.Count == 0)
        {
            return [];
        }

        var ordered = ranges
            .OrderBy(range => range.Start)
            .ThenBy(range => range.End)
            .ToArray();
        var merged = new List<(int Start, int End)> { ordered[0] };

        foreach (var range in ordered.Skip(1))
        {
            var previous = merged[^1];
            if (range.Start <= previous.End + 1)
            {
                merged[^1] = (previous.Start, Math.Max(previous.End, range.End));
            }
            else
            {
                merged.Add(range);
            }
        }

        return merged;
    }

    private static string[] SplitDefinitionLines(string definition)
    {
        var normalized = definition.Replace("\r\n", "\n").Replace('\r', '\n');
        if (normalized.EndsWith('\n'))
        {
            normalized = normalized[..^1];
        }

        return normalized.Length == 0
            ? [string.Empty]
            : normalized.Split('\n');
    }

    internal static ModuleFileDiff BuildLineDiff(string databaseDefinition, string fileText, int contextLines)
    {
        return BuildLineDiff(
            databaseDefinition,
            fileText,
            new DiffOutputOptions(
                "compact",
                Math.Clamp(contextLines, 0, MaxModuleContextLines),
                DefaultCompactDiffHunks,
                DefaultCompactDiffLinesPerSide,
                true));
    }

    private static ModuleFileDiff BuildLineDiff(string databaseDefinition, string fileText, DiffOutputOptions options)
    {
        var databaseLines = SplitDefinitionLines(databaseDefinition);
        var fileLines = SplitDefinitionLines(fileText);
        var segments = BuildDiffChangeSegments(databaseLines, fileLines);
        if (segments.Count == 0)
        {
            return new ModuleFileDiff(true, null, 0, 0, options.Mode, false, 0, 0, 0, []);
        }

        var hunks = segments
            .Select(segment => BuildDiffHunk(databaseLines, fileLines, segment, options))
            .ToArray();
        var visibleHunks = hunks.Take(options.MaxHunks).ToArray();
        var omittedHunkCount = Math.Max(0, hunks.Length - visibleHunks.Length);
        var linesTruncated = visibleHunks.Any(hunk => hunk.DatabaseLinesTruncated || hunk.FileLinesTruncated);

        return new ModuleFileDiff(
            false,
            segments.Min(segment => Math.Min(segment.DatabaseDisplayLine, segment.FileDisplayLine)),
            segments.Sum(segment => segment.DatabaseChangedLineCount),
            segments.Sum(segment => segment.FileChangedLineCount),
            options.Mode,
            omittedHunkCount > 0 || linesTruncated,
            hunks.Length,
            visibleHunks.Length,
            omittedHunkCount,
            visibleHunks);
    }

    internal static ModuleFileDiff BuildLineDiff(
        string databaseDefinition,
        string fileText,
        int? contextLines,
        string? diffMode,
        int? maxHunks,
        int? maxDiffLinesPerSide)
    {
        return BuildLineDiff(
            databaseDefinition,
            fileText,
            BuildDiffOutputOptions(contextLines, diffMode, maxHunks, maxDiffLinesPerSide));
    }

    private static List<DiffChangeSegment> BuildDiffChangeSegments(string[] databaseLines, string[] fileLines)
    {
        var segments = new List<DiffChangeSegment>();
        var databaseIndex = 0;
        var fileIndex = 0;

        while (databaseIndex < databaseLines.Length || fileIndex < fileLines.Length)
        {
            if (databaseIndex < databaseLines.Length
                && fileIndex < fileLines.Length
                && string.Equals(databaseLines[databaseIndex], fileLines[fileIndex], StringComparison.Ordinal))
            {
                databaseIndex++;
                fileIndex++;
                continue;
            }

            var databaseStart = databaseIndex;
            var fileStart = fileIndex;
            var sync = FindNextDiffSync(databaseLines, fileLines, databaseIndex, fileIndex);
            if (sync is null)
            {
                segments.Add(new DiffChangeSegment(databaseStart, databaseLines.Length - 1, fileStart, fileLines.Length - 1));
                break;
            }

            segments.Add(new DiffChangeSegment(databaseStart, sync.Value.DatabaseIndex - 1, fileStart, sync.Value.FileIndex - 1));
            databaseIndex = sync.Value.DatabaseIndex;
            fileIndex = sync.Value.FileIndex;
        }

        return segments
            .Where(segment => segment.DatabaseChangedLineCount > 0 || segment.FileChangedLineCount > 0)
            .ToList();
    }

    private static (int DatabaseIndex, int FileIndex)? FindNextDiffSync(
        string[] databaseLines,
        string[] fileLines,
        int databaseIndex,
        int fileIndex)
    {
        var maxDatabaseIndex = Math.Min(databaseLines.Length - 1, databaseIndex + MaxDiffSyncLookahead);
        var maxFileIndex = Math.Min(fileLines.Length - 1, fileIndex + MaxDiffSyncLookahead);
        for (var offset = 1; offset <= MaxDiffSyncLookahead; offset++)
        {
            var candidateDatabaseIndex = databaseIndex + offset;
            if (candidateDatabaseIndex <= maxDatabaseIndex
                && fileIndex < fileLines.Length
                && IsDiffSyncLine(databaseLines[candidateDatabaseIndex])
                && string.Equals(databaseLines[candidateDatabaseIndex], fileLines[fileIndex], StringComparison.Ordinal))
            {
                return (candidateDatabaseIndex, fileIndex);
            }

            var candidateFileIndex = fileIndex + offset;
            if (candidateFileIndex <= maxFileIndex
                && databaseIndex < databaseLines.Length
                && IsDiffSyncLine(fileLines[candidateFileIndex])
                && string.Equals(databaseLines[databaseIndex], fileLines[candidateFileIndex], StringComparison.Ordinal))
            {
                return (databaseIndex, candidateFileIndex);
            }
        }

        (int DatabaseIndex, int FileIndex)? best = null;
        var bestDistance = int.MaxValue;
        for (var i = databaseIndex + 1; i <= maxDatabaseIndex; i++)
        {
            if (!IsDiffSyncLine(databaseLines[i]))
            {
                continue;
            }

            for (var j = fileIndex + 1; j <= maxFileIndex; j++)
            {
                if (!string.Equals(databaseLines[i], fileLines[j], StringComparison.Ordinal))
                {
                    continue;
                }

                var distance = (i - databaseIndex) + (j - fileIndex);
                if (distance < bestDistance)
                {
                    best = (i, j);
                    bestDistance = distance;
                }
            }
        }

        return best;
    }

    private static bool IsDiffSyncLine(string line)
    {
        return line.Trim().Length > 2;
    }

    private static ModuleFileDiffHunk BuildDiffHunk(
        string[] databaseLines,
        string[] fileLines,
        DiffChangeSegment segment,
        DiffOutputOptions options)
    {
        var databaseRange = BuildHunkRange(databaseLines.Length, segment.DatabaseStartLine, segment.DatabaseEndLine, options.ContextLines);
        var fileRange = BuildHunkRange(fileLines.Length, segment.FileStartLine, segment.FileEndLine, options.ContextLines);

        var databaseDiffLines = BuildDiffLines(
            databaseLines,
            databaseRange.Start,
            databaseRange.End,
            segment.DatabaseStartLine,
            segment.DatabaseEndLine,
            options.IncludeLines,
            options.MaxDiffLinesPerSide,
            out var databaseLinesTruncated);
        var fileDiffLines = BuildDiffLines(
            fileLines,
            fileRange.Start,
            fileRange.End,
            segment.FileStartLine,
            segment.FileEndLine,
            options.IncludeLines,
            options.MaxDiffLinesPerSide,
            out var fileLinesTruncated);

        return new ModuleFileDiffHunk(
            databaseRange.Start,
            databaseRange.End,
            fileRange.Start,
            fileRange.End,
            databaseLinesTruncated,
            fileLinesTruncated,
            databaseDiffLines,
            fileDiffLines);
    }

    private static (int Start, int End) BuildHunkRange(int lineCount, int changedStart, int changedEnd, int contextLines)
    {
        if (lineCount == 0)
        {
            return (1, 0);
        }

        if (changedStart <= changedEnd)
        {
            return (
                Math.Max(1, changedStart - contextLines),
                Math.Min(lineCount, changedEnd + contextLines));
        }

        var anchor = Math.Clamp(changedStart, 1, lineCount);
        return (
            Math.Max(1, anchor - contextLines),
            Math.Min(lineCount, anchor + contextLines));
    }

    private static ModuleFileDiffLine[] BuildDiffLines(
        string[] lines,
        int startLine,
        int endLine,
        int changedStart,
        int changedEnd,
        bool includeLines,
        int maxDiffLinesPerSide,
        out bool truncated)
    {
        truncated = false;
        if (!includeLines)
        {
            return [];
        }

        if (lines.Length == 0 || startLine > endLine)
        {
            return [];
        }

        var result = new List<ModuleFileDiffLine>();
        for (var lineNumber = startLine; lineNumber <= endLine; lineNumber++)
        {
            if (result.Count >= maxDiffLinesPerSide)
            {
                truncated = true;
                break;
            }

            result.Add(new ModuleFileDiffLine(
                lineNumber,
                lines[lineNumber - 1],
                lineNumber >= changedStart && lineNumber <= changedEnd));
        }

        return result.ToArray();
    }

    private static string NormalizeTextForComparison(string text)
    {
        return string.Join(
                "\n",
                SplitDefinitionLines(text.Trim('\uFEFF'))
                    .Select(line => line.TrimEnd()))
            .Trim();
    }

    internal static string NormalizeSqlModuleTextForComparison(string text)
    {
        return string.Join(
                "\n",
                BuildSqlModuleComparableLines(text).Select(line => line.Text))
            .Trim();
    }

    internal static string NormalizeSqlModuleTokens(string text, bool includeComments)
    {
        var comparable = NormalizeSqlModuleTextForComparison(text);
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        IList<ParseError> errors;
        var tokens = parser.GetTokenStream(new StringReader(comparable), out errors);
        if (errors.Count > 0)
        {
            return comparable;
        }

        return string.Join(
            "\n",
            tokens
                .Where(token => token.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.EndOfFile or TSqlTokenType.Go))
                .Where(token => includeComments
                    || token.TokenType is not (TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment))
                .Select(token =>
                {
                    var textValue = token.TokenType is TSqlTokenType.AsciiStringLiteral or TSqlTokenType.UnicodeStringLiteral
                        ? token.Text
                        : token.Text.ToUpperInvariant();
                    return $"{token.TokenType}:{textValue}";
                }));
    }

    internal static ModuleBodyDifference? FindFirstBodyDifference(string databaseDefinition, string fileText)
    {
        var databaseLines = BuildSqlModuleComparableLines(databaseDefinition);
        var fileLines = BuildSqlModuleComparableLines(fileText);
        var maxLineCount = Math.Max(databaseLines.Length, fileLines.Length);
        for (var i = 0; i < maxLineCount; i++)
        {
            var databaseLine = i < databaseLines.Length ? databaseLines[i] : null;
            var fileLine = i < fileLines.Length ? fileLines[i] : null;
            if (string.Equals(databaseLine?.Text, fileLine?.Text, StringComparison.Ordinal))
            {
                continue;
            }

            return new ModuleBodyDifference(i + 1, databaseLine?.OriginalLineNumber, fileLine?.OriginalLineNumber);
        }

        return null;
    }

    private static SqlModuleComparableLine[] BuildSqlModuleComparableLines(string text)
    {
        var lines = SplitDefinitionLines(text.Trim('\uFEFF'))
            .Select((line, index) => new SqlModuleComparableLine(index + 1, line.TrimEnd()))
            .ToList();

        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[0].Text))
        {
            lines.RemoveAt(0);
        }

        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1].Text))
        {
            lines.RemoveAt(lines.Count - 1);
        }

        while (lines.Count > 0
               && (SqlBatchSeparatorRegex.IsMatch(lines[0].Text)
                   || SqlSessionSetRegex.IsMatch(lines[0].Text)
                   || string.IsNullOrWhiteSpace(lines[0].Text)))
        {
            lines.RemoveAt(0);
        }

        while (lines.Count > 0
               && (SqlBatchSeparatorRegex.IsMatch(lines[^1].Text)
                   || string.IsNullOrWhiteSpace(lines[^1].Text)))
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var moduleHeaderIndex = lines.FindIndex(line => SqlModuleCreateRegex.IsMatch(line.Text));
        if (moduleHeaderIndex > 0)
        {
            // Comments and deployment directives before CREATE/ALTER are batch wrapper,
            // not part of sys.sql_modules.definition.
            lines.RemoveRange(0, moduleHeaderIndex);
        }

        if (lines.Count > 0 && SqlModuleCreateRegex.IsMatch(lines[0].Text))
        {
            lines[0] = lines[0] with
            {
                Text = SqlModuleCreateRegex.Replace(lines[0].Text, match =>
                {
                    var objectType = match.Groups[1].Value.StartsWith("PROC", StringComparison.OrdinalIgnoreCase)
                        ? "PROCEDURE"
                        : Regex.Replace(match.Groups[1].Value.ToUpperInvariant(), @"\s+", " ");
                    return $"CREATE {objectType}";
                })
            };
        }

        return lines.ToArray();
    }

    internal static TempTableAnalysis AnalyzeTempTables(string definition)
    {
        var lines = SplitDefinitionLines(definition);
        var tables = new Dictionary<string, TempTableBuilder>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < lines.Length; i++)
        {
            var lineNumber = i + 1;
            var line = lines[i];
            foreach (Match match in TempTableNameRegex.Matches(line))
            {
                var tableName = match.Value;
                var builder = GetTempTableBuilder(tables, tableName);
                builder.SetFirstLine(lineNumber);
                var statement = BuildTempTableStatement(lines, i);
                var operation = ClassifyTempTableOperation(statement.CompactText, tableName);
                var referenceColumns = ExtractTempTableReferenceColumns(statement.CompactText, tableName, operation);
                builder.References.Add(new TempTableReference(
                    lineNumber,
                    operation,
                    BuildStatementPreview(statement.CompactText),
                    statement.EndLine,
                    referenceColumns));
                builder.ColumnFlowEvents.AddRange(referenceColumns
                    .Select(column => new TempTableColumnFlowEvent(column, operation, lineNumber)));

                if (operation is "create_table" or "select_into")
                {
                    builder.Creations.Add(new TempTableCreation(
                        lineNumber,
                        operation,
                        BuildStatementPreview(statement.CompactText),
                        statement.EndLine,
                        referenceColumns));
                }

                if (operation == "create_table")
                {
                    var columns = ExtractTempTableColumns(lines, i);
                    builder.Columns.AddRange(columns);
                    builder.ColumnFlowEvents.AddRange(columns
                        .Select(column => new TempTableColumnFlowEvent(column.Name, "create_table", column.LineNumber)));
                }
            }
        }

        var items = tables.Values
            .OrderBy(table => table.FirstLine)
            .Select(table => new TempTableInfo(
                table.Name,
                table.FirstLine,
                table.Creations.ToArray(),
                table.Columns
                    .GroupBy(column => column.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .ToArray(),
                table.References
                    .GroupBy(reference => new { reference.LineNumber, reference.Operation, reference.Text })
                    .Select(group => group.First())
                    .OrderBy(reference => reference.LineNumber)
                    .ToArray(),
                table.References
                    .GroupBy(reference => reference.Operation, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(group => group.Key)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase),
                BuildTempTableColumnFlow(table)))
            .ToArray();

        return new TempTableAnalysis(items);
    }

    private static TempTableColumnFlow[] BuildTempTableColumnFlow(TempTableBuilder table)
    {
        return table.ColumnFlowEvents
            .Where(flow => !string.IsNullOrWhiteSpace(flow.Column))
            .GroupBy(flow => flow.Column, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key)
            .Select(group => new TempTableColumnFlow(
                group.Key,
                group
                    .GroupBy(flow => flow.Operation, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(operationGroup => operationGroup.Key)
                    .ToDictionary(operationGroup => operationGroup.Key, operationGroup => operationGroup.Count(), StringComparer.OrdinalIgnoreCase),
                group.Select(flow => flow.LineNumber).Distinct().OrderBy(line => line).ToArray()))
            .ToArray();
    }

    private static TempTableBuilder GetTempTableBuilder(
        Dictionary<string, TempTableBuilder> tables,
        string tableName)
    {
        if (!tables.TryGetValue(tableName, out var builder))
        {
            builder = new TempTableBuilder(tableName);
            tables.Add(tableName, builder);
        }

        return builder;
    }

    private static string ClassifyTempTableOperation(string line, string tableName)
    {
        var normalized = NormalizeSqlLine(line);
        var table = Regex.Escape(tableName);

        if (Regex.IsMatch(normalized, $@"\bCREATE\s+TABLE\s+{table}\b", RegexOptions.IgnoreCase))
        {
            return "create_table";
        }

        if (Regex.IsMatch(normalized, $@"\bINSERT\s+(?:INTO\s+)?{table}\b", RegexOptions.IgnoreCase))
        {
            return "insert";
        }

        if (Regex.IsMatch(normalized, $@"\bINTO\s+{table}\b", RegexOptions.IgnoreCase))
        {
            return "select_into";
        }

        if (Regex.IsMatch(normalized, $@"\bUPDATE\s+{table}\b", RegexOptions.IgnoreCase))
        {
            return "update";
        }

        if (Regex.IsMatch(normalized, $@"\bUPDATE\s+\w+\b.*\bFROM\s+{table}\b", RegexOptions.IgnoreCase))
        {
            return "update";
        }

        if (Regex.IsMatch(normalized, $@"\bDELETE\s+(?:FROM\s+)?{table}\b", RegexOptions.IgnoreCase))
        {
            return "delete";
        }

        if (Regex.IsMatch(normalized, $@"\bJOIN\s+{table}\b", RegexOptions.IgnoreCase))
        {
            return "join";
        }

        if (Regex.IsMatch(normalized, $@"\bFROM\s+{table}\b", RegexOptions.IgnoreCase))
        {
            return "read";
        }

        if (Regex.IsMatch(normalized, $@"\bMERGE\s+{table}\b", RegexOptions.IgnoreCase))
        {
            return "merge";
        }

        return "reference";
    }

    private static string NormalizeSqlLine(string line)
    {
        return Regex.Replace(line, @"\s+", " ").Trim();
    }

    private static TempTableStatement BuildTempTableStatement(string[] lines, int lineIndex)
    {
        var start = lineIndex;
        for (var i = lineIndex; i >= Math.Max(0, lineIndex - 8); i--)
        {
            var trimmed = lines[i].Trim();
            if (i < lineIndex && trimmed.Contains(';', StringComparison.Ordinal))
            {
                break;
            }

            start = i;
            if (Regex.IsMatch(trimmed, @"^(CREATE\s+TABLE|SELECT|INSERT|UPDATE|DELETE|MERGE)\b", RegexOptions.IgnoreCase))
            {
                break;
            }

            if (i < lineIndex && string.IsNullOrWhiteSpace(trimmed))
            {
                start = i + 1;
                break;
            }
        }

        var end = lineIndex;
        for (var i = lineIndex; i < Math.Min(lines.Length, lineIndex + 40); i++)
        {
            var trimmed = lines[i].Trim();
            if (i > lineIndex
                && Regex.IsMatch(trimmed, @"^(CREATE\s+TABLE|SELECT|INSERT|UPDATE|DELETE|MERGE)\b", RegexOptions.IgnoreCase))
            {
                end = i - 1;
                break;
            }

            end = i;
            if (trimmed.Contains(';', StringComparison.Ordinal))
            {
                break;
            }
        }

        var text = string.Join(Environment.NewLine, lines.Skip(start).Take(end - start + 1));
        return new TempTableStatement(start + 1, end + 1, text, NormalizeSqlLine(text));
    }

    private static string BuildStatementPreview(string compactText)
    {
        return compactText.Length <= 500
            ? compactText
            : string.Concat(compactText.AsSpan(0, 500), "...<truncated>");
    }

    private static string[] ExtractTempTableReferenceColumns(string statement, string tableName, string operation)
    {
        return operation switch
        {
            "insert" => ExtractInsertTargetColumns(statement, tableName),
            "select_into" => ExtractSelectIntoColumns(statement, tableName),
            "update" => ExtractUpdateSetColumns(statement),
            "create_table" => [],
            _ => []
        };
    }

    private static string[] ExtractInsertTargetColumns(string statement, string tableName)
    {
        var match = Regex.Match(
            statement,
            $@"\bINSERT\s+(?:INTO\s+)?{Regex.Escape(tableName)}\s*\((?<columns>[^)]*)\)",
            RegexOptions.IgnoreCase);

        return match.Success
            ? ParseColumnList(match.Groups["columns"].Value)
            : [];
    }

    private static string[] ExtractSelectIntoColumns(string statement, string tableName)
    {
        var match = Regex.Match(
            statement,
            $@"\bSELECT\s+(?<select>.*?)\s+\bINTO\s+{Regex.Escape(tableName)}\b",
            RegexOptions.IgnoreCase);

        return match.Success
            ? SplitTopLevelCommas(match.Groups["select"].Value)
                .Select(ExtractProjectionColumnName)
                .Where(column => !string.IsNullOrWhiteSpace(column))
                .Select(column => column!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [];
    }

    private static string[] ExtractUpdateSetColumns(string statement)
    {
        var match = Regex.Match(
            statement,
            @"\bSET\s+(?<set>.*?)(?:\s+FROM\b|\s+WHERE\b|\s+OUTPUT\b|$)",
            RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return [];
        }

        return SplitTopLevelCommas(match.Groups["set"].Value)
            .Select(item => item.Split('=', 2)[0])
            .Select(NormalizeColumnToken)
            .Where(column => !string.IsNullOrWhiteSpace(column))
            .Select(column => column!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string[] ParseColumnList(string text)
    {
        return SplitTopLevelCommas(text)
            .Select(NormalizeColumnToken)
            .Where(column => !string.IsNullOrWhiteSpace(column))
            .Select(column => column!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? ExtractProjectionColumnName(string expression)
    {
        var item = expression.Trim();
        if (item.Length == 0 || item == "*")
        {
            return null;
        }

        var asMatch = Regex.Match(item, @"\bAS\s+(?<name>\[?[A-Za-z_][A-Za-z0-9_]*\]?)$", RegexOptions.IgnoreCase);
        if (asMatch.Success)
        {
            return NormalizeColumnToken(asMatch.Groups["name"].Value);
        }

        var trailingAlias = Regex.Match(item, @"\s+(?<name>\[?[A-Za-z_][A-Za-z0-9_]*\]?)$");
        if (trailingAlias.Success
            && !item.EndsWith(")", StringComparison.Ordinal)
            && !item.Contains("=", StringComparison.Ordinal))
        {
            return NormalizeColumnToken(trailingAlias.Groups["name"].Value);
        }

        var lastIdentifier = Regex.Match(item, @"(?:\.|\b)(?<name>\[?[A-Za-z_][A-Za-z0-9_]*\]?)$");
        return lastIdentifier.Success
            ? NormalizeColumnToken(lastIdentifier.Groups["name"].Value)
            : null;
    }

    private static string? NormalizeColumnToken(string token)
    {
        var normalized = token.Trim().TrimEnd(',');
        if (normalized.Length == 0)
        {
            return null;
        }

        if (normalized.Contains('.', StringComparison.Ordinal))
        {
            normalized = normalized[(normalized.LastIndexOf('.') + 1)..];
        }

        normalized = normalized.Trim().Trim('[', ']');
        return Regex.IsMatch(normalized, @"^[A-Za-z_][A-Za-z0-9_]*$")
            ? normalized
            : null;
    }

    private static string[] SplitTopLevelCommas(string text)
    {
        var result = new List<string>();
        var start = 0;
        var depth = 0;
        var bracketDepth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '[')
            {
                bracketDepth++;
            }
            else if (ch == ']' && bracketDepth > 0)
            {
                bracketDepth--;
            }
            else if (bracketDepth == 0 && ch == '(')
            {
                depth++;
            }
            else if (bracketDepth == 0 && ch == ')' && depth > 0)
            {
                depth--;
            }
            else if (bracketDepth == 0 && depth == 0 && ch == ',')
            {
                result.Add(text[start..i]);
                start = i + 1;
            }
        }

        result.Add(text[start..]);
        return result
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .ToArray();
    }

    private static IReadOnlyList<TempTableColumn> ExtractTempTableColumns(string[] lines, int createLineIndex)
    {
        var columns = new List<TempTableColumn>();
        var openParenSeen = false;
        for (var i = createLineIndex; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!openParenSeen)
            {
                var openIndex = line.IndexOf('(');
                if (openIndex < 0)
                {
                    continue;
                }

                openParenSeen = true;
                line = line[(openIndex + 1)..];
            }

            var closeIndex = line.IndexOf(')');
            var candidate = closeIndex >= 0 ? line[..closeIndex] : line;
            var column = ParseTempTableColumn(i + 1, candidate);
            if (column is not null)
            {
                columns.Add(column);
            }

            if (closeIndex >= 0)
            {
                break;
            }
        }

        return columns;
    }

    private static TempTableColumn? ParseTempTableColumn(int lineNumber, string line)
    {
        var trimmed = line.Trim().TrimEnd(',');
        if (trimmed.Length == 0
            || trimmed.StartsWith("--", StringComparison.Ordinal)
            || trimmed.StartsWith("CONSTRAINT", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("PRIMARY ", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("UNIQUE ", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("INDEX ", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("CHECK ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var match = Regex.Match(trimmed, @"^\[?(?<name>[A-Za-z_][A-Za-z0-9_]*)\]?\s+(?<definition>.+)$");
        return match.Success
            ? new TempTableColumn(lineNumber, match.Groups["name"].Value, match.Groups["definition"].Value.Trim())
            : null;
    }

    internal static SqlTemplateApplication ApplySqlTemplateValues(
        string sql,
        IReadOnlyDictionary<string, object?>? templateValues)
    {
        if (templateValues is null || templateValues.Count == 0)
        {
            return new SqlTemplateApplication(sql, []);
        }

        if (templateValues.Count > 50)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Too many SQL template values.",
                templateValues.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "Pass at most 50 template placeholder replacements.");
        }

        var result = sql;
        var replacements = new List<SqlTemplateReplacement>();
        var named = new Dictionary<string, (string Value, int Index)>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (rawKey, rawValue) in templateValues)
        {
            var placeholder = NormalizeSqlTemplatePlaceholder(rawKey);
            if (!seen.Add(placeholder))
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "Duplicate SQL template placeholder.",
                    placeholder,
                    "Use unique placeholder keys. 0 and {0} refer to the same placeholder.");
            }

            var value = ConvertSqlTemplateValue(rawValue);
            if (placeholder[0] == ':')
            {
                named.Add(placeholder, (value, replacements.Count));
                replacements.Add(new SqlTemplateReplacement(placeholder, false, 0, value.Length));
                continue;
            }

            // Preserve the existing textual, sequential replacement semantics for numeric UI fragments.
            var occurrences = CountOccurrences(result, placeholder);
            if (occurrences > 0)
            {
                result = result.Replace(placeholder, value, StringComparison.Ordinal);
            }

            replacements.Add(new SqlTemplateReplacement(
                placeholder,
                occurrences > 0,
                occurrences,
                value.Length));
        }

        if (named.Count > 0)
        {
            result = ReplaceNamedPlaceholders(result, named, replacements);
        }

        return new SqlTemplateApplication(result, replacements.ToArray());
    }

    private static string ReplaceNamedPlaceholders(
        string sql,
        Dictionary<string, (string Value, int Index)> named,
        List<SqlTemplateReplacement> replacements)
    {
        // ScriptDom tokenizes quoted text, nested comments and :: separately. Match the entire
        // adjacent token (including SQL keywords), never a prefix, and never rescan inserted SQL.
        var tokens = new TSql180Parser(initialQuotedIdentifiers: true).GetTokenStream(new StringReader(sql), out _);
        var result = new StringBuilder(sql.Length);
        var start = 0;
        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            var colon = tokens[i];
            if (colon.TokenType != TSqlTokenType.Colon || (colon.Offset > 0 && sql[colon.Offset - 1] == ':'))
            {
                continue;
            }

            var name = tokens[i + 1];
            if (name.Offset != colon.Offset + 1 || !named.TryGetValue(":" + name.Text, out var match))
            {
                continue;
            }

            result.Append(sql, start, colon.Offset - start).Append(match.Value);
            start = name.Offset + name.Text.Length;
            var info = replacements[match.Index];
            replacements[match.Index] = info with { Applied = true, Occurrences = info.Occurrences + 1 };
        }

        return start == 0 ? sql : result.Append(sql, start, sql.Length - start).ToString();
    }

    private static string NormalizeSqlTemplatePlaceholder(string rawKey)
    {
        var key = rawKey.Trim();
        if (Regex.IsMatch(key, @"^:[A-Za-z_][A-Za-z0-9_]*$"))
        {
            return key;
        }

        var match = Regex.Match(key, @"^(?:\{(?<index>\d{1,3})\}|(?<index>\d{1,3}))$");
        if (!match.Success)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Invalid SQL template placeholder.",
                rawKey,
                "Use 0, {0}, or a case-sensitive name such as :PageIndex (colon required).");
        }

        return $"{{{match.Groups["index"].Value}}}";
    }

    private static string ConvertSqlTemplateValue(object? rawValue)
    {
        var value = NormalizeParameterValue(rawValue);
        var text = value switch
        {
            null => "NULL",
            bool boolean => boolean ? "1" : "0",
            int integer => integer.ToString(System.Globalization.CultureInfo.InvariantCulture),
            long integer => integer.ToString(System.Globalization.CultureInfo.InvariantCulture),
            decimal number => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            double number => number.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            string sqlFragment => sqlFragment,
            _ => throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Unsupported SQL template value type.",
                value.GetType().Name,
                "Use JSON string, number, boolean, or null values.")
        };

        if (text.Length > 8000)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "SQL template value is too long.",
                text.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "Use a shorter SQL fragment.");
        }

        return text;
    }

    private static int CountOccurrences(string text, string token)
    {
        var count = 0;
        var start = 0;
        while (start < text.Length)
        {
            var index = text.IndexOf(token, start, StringComparison.Ordinal);
            if (index < 0)
            {
                break;
            }

            count++;
            start = index + token.Length;
        }

        return count;
    }

    internal static IReadOnlyList<UserSqlParameterSpec> BuildUserSqlParameters(
        IReadOnlyDictionary<string, object?>? parameters)
    {
        if (parameters is null || parameters.Count == 0)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<UserSqlParameterSpec>();
        foreach (var (rawName, rawValue) in parameters)
        {
            var name = NormalizeParameterName(rawName);
            if (!seen.Add(name))
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "Duplicate SQL parameter name.",
                    name,
                    "Use unique parameter names after removing the optional @ prefix.");
            }

            result.Add(BuildUserSqlParameter(name, rawValue));
        }

        return result;
    }

    private static UserSqlParameterSpec BuildUserSqlParameter(string name, object? rawValue)
    {
        var value = NormalizeParameterValue(rawValue);
        return value switch
        {
            null => new UserSqlParameterSpec(name, null, SqlDbType.NVarChar, 4000, $"{name} nvarchar(4000)"),
            bool boolean => new UserSqlParameterSpec(name, boolean, SqlDbType.Bit, null, $"{name} bit"),
            int integer => new UserSqlParameterSpec(name, integer, SqlDbType.Int, null, $"{name} int"),
            long integer => new UserSqlParameterSpec(name, integer, SqlDbType.BigInt, null, $"{name} bigint"),
            decimal number => new UserSqlParameterSpec(name, number, SqlDbType.Decimal, null, $"{name} decimal(38,10)"),
            double number => new UserSqlParameterSpec(name, number, SqlDbType.Float, null, $"{name} float"),
            DateTime dateTime => new UserSqlParameterSpec(name, dateTime, SqlDbType.DateTime2, null, $"{name} datetime2"),
            DateTimeOffset dateTimeOffset => new UserSqlParameterSpec(name, dateTimeOffset, SqlDbType.DateTimeOffset, null, $"{name} datetimeoffset"),
            Guid guid => new UserSqlParameterSpec(name, guid, SqlDbType.UniqueIdentifier, null, $"{name} uniqueidentifier"),
            string text => new UserSqlParameterSpec(
                name,
                text,
                SqlDbType.NVarChar,
                text.Length > 4000 ? -1 : 4000,
                text.Length > 4000 ? $"{name} nvarchar(max)" : $"{name} nvarchar(4000)"),
            _ => throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Unsupported SQL parameter value type.",
                $"{name}: {value.GetType().Name}",
                "Use JSON string, number, boolean, or null values.")
        };
    }

    private static object? NormalizeParameterValue(object? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value is JsonElement element)
        {
            return element.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.Undefined => null,
                JsonValueKind.String => element.GetString(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number when element.TryGetInt32(out var intValue) => intValue,
                JsonValueKind.Number when element.TryGetInt64(out var longValue) => longValue,
                JsonValueKind.Number when element.TryGetDecimal(out var decimalValue) => decimalValue,
                JsonValueKind.Number when element.TryGetDouble(out var doubleValue) => doubleValue,
                _ => throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "Unsupported SQL parameter JSON value.",
                    element.ValueKind.ToString(),
                    "Use JSON string, number, boolean, or null values.")
            };
        }

        return value;
    }

    private static string NormalizeParameterName(string rawName)
    {
        var name = rawName.Trim();
        if (name.StartsWith('@'))
        {
            name = name[1..];
        }

        if (name.Length is < 1 or > 128
            || !(char.IsAsciiLetter(name[0]) || name[0] == '_')
            || name.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '_')))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Invalid SQL parameter name.",
                rawName,
                "Use names like id, customer_id, or @customer_id.");
        }

        return $"@{name}";
    }

    private static string BuildParameterDefinitionList(IReadOnlyList<UserSqlParameterSpec> parameters)
    {
        return string.Join(", ", parameters.Select(parameter => parameter.Definition));
    }

    private static object ToParameterSummary(UserSqlParameterSpec parameter)
    {
        return new
        {
            name = parameter.Name,
            sqlType = parameter.Definition[(parameter.Name.Length + 1)..]
        };
    }

    private static string BuildLikeAny(string expression, int termCount)
    {
        return string.Join(" OR ", Enumerable.Range(0, termCount).Select(i => $"{expression} LIKE @term{i}"));
    }

    private static string BuildInPredicate(
        string expression,
        string parameterPrefix,
        IReadOnlyList<string> values,
        List<SqlParameter> parameters)
    {
        if (values.Count == 0)
        {
            return "1=0";
        }

        var parameterNames = new List<string>();
        for (var i = 0; i < values.Count; i++)
        {
            var parameterName = $"@{parameterPrefix}{i}";
            parameterNames.Add(parameterName);
            parameters.Add(new SqlParameter(parameterName, SqlDbType.NVarChar, 2) { Value = values[i] });
        }

        return $"{expression} IN ({string.Join(", ", parameterNames)})";
    }

    internal async Task<object> ValidateTextSearchTargetsAsync(bool hasViewDefinition, CancellationToken cancellationToken)
    {
        if (!hasViewDefinition || _options.Policy?.Has(SqlPermission.ViewDefinition) == false)
            return new { skipped = true, checkedTargetCount = 0, reason = "VIEW DEFINITION is required for column validation." };

        var enabledTargets = _options.TextSearch.Targets
            .Where(target => target.Enabled)
            .ToArray();

        if (enabledTargets.Length == 0)
        {
            return new
            {
                ok = true,
                checkedTargetCount = 0,
                invalidTargetCount = 0,
                targets = Array.Empty<object>()
            };
        }

        var validNameTargets = enabledTargets
            .Where(target => IsValidTextSearchTarget(target))
            .ToArray();
        var columnLookup = await LoadTextSearchTargetColumnsAsync(validNameTargets, cancellationToken);

        var targetResults = enabledTargets
            .Select(target => BuildTextSearchTargetValidation(target, columnLookup))
            .ToArray();

        return new
        {
            ok = targetResults.All(target => target.Ok),
            checkedTargetCount = targetResults.Length,
            invalidTargetCount = targetResults.Count(target => !target.Ok),
            targets = targetResults.Select(target => new
            {
                target.Profile,
                target.Schema,
                target.Table,
                target.TextColumn,
                target.Ok,
                target.TableExists,
                target.IdentifierConfigOk,
                target.ConfiguredColumns,
                target.MissingColumns,
                target.Hint
            }).ToArray()
        };
    }

    private async Task<Dictionary<string, HashSet<string>>> LoadTextSearchTargetColumnsAsync(
        IReadOnlyList<TextSearchTargetOptions> targets,
        CancellationToken cancellationToken)
    {
        if (targets.Count == 0)
        {
            return new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        }

        var parameters = new List<SqlParameter>();
        var predicates = new List<string>();
        for (var i = 0; i < targets.Count; i++)
        {
            var schemaParameter = $"@schema{i}";
            var tableParameter = $"@table{i}";
            parameters.Add(new SqlParameter(schemaParameter, SqlDbType.NVarChar, 128) { Value = targets[i].Schema });
            parameters.Add(new SqlParameter(tableParameter, SqlDbType.NVarChar, 128) { Value = targets[i].Table });
            predicates.Add($"(S.name={schemaParameter} AND O.name={tableParameter})");
        }

        var sql = $"""
                   SELECT
                       schema_name=S.name,
                       object_name=O.name,
                       column_name=C.name
                   FROM sys.objects O
                   INNER JOIN sys.schemas S ON S.schema_id=O.schema_id
                   INNER JOIN sys.columns C ON C.object_id=O.object_id
                   WHERE O.type IN (N'U', N'V')
                       AND ({string.Join(" OR ", predicates)})
                   ORDER BY S.name, O.name, C.column_id;
                   """;

        var rows = await QueryAsync(
            sql,
            parameters,
            reader => new
            {
                Schema = reader.GetString("schema_name"),
                Name = reader.GetString("object_name"),
                Column = reader.GetString("column_name")
            },
            cancellationToken);

        var lookup = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in rows.GroupBy(row => BuildTargetKey(row.Schema, row.Name), StringComparer.OrdinalIgnoreCase))
        {
            lookup[group.Key] = group
                .Select(row => row.Column)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        return lookup;
    }

    private static TextSearchTargetValidation BuildTextSearchTargetValidation(
        TextSearchTargetOptions target,
        IReadOnlyDictionary<string, HashSet<string>> columnLookup)
    {
        var identifierConfigOk = IsValidTextSearchTarget(target);
        var configuredColumns = GetConfiguredTextSearchColumns(target).ToArray();
        var targetKey = BuildTargetKey(target.Schema, target.Table);
        var tableExists = columnLookup.TryGetValue(targetKey, out var existingColumns);
        var missingColumns = identifierConfigOk && tableExists
            ? configuredColumns
                .Where(column => !existingColumns!.Contains(column))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : configuredColumns;
        var ok = identifierConfigOk && tableExists && missingColumns.Length == 0;

        var hint = ok
            ? null
            : !identifierConfigOk
                ? "Check textSearch target identifiers; only simple schema, table, and column names are allowed."
                : !tableExists
                    ? "Check that the configured table or view exists in the target database."
                    : "Check configured textSearch column names against the target table or view.";

        return new TextSearchTargetValidation(
            target.Profile,
            target.Schema,
            target.Table,
            target.TextColumn,
            ok,
            tableExists,
            identifierConfigOk,
            configuredColumns,
            missingColumns,
            hint);
    }

    private static int? NormalizeMaxLengthBytes(short maxLength)
    {
        return maxLength < 0 ? -1 : maxLength;
    }

    internal static int? NormalizeMaxLengthCharacters(short maxLength, string dataType)
    {
        if (dataType.Equals("nvarchar", StringComparison.OrdinalIgnoreCase)
            || dataType.Equals("nchar", StringComparison.OrdinalIgnoreCase)
            || dataType.Equals("sysname", StringComparison.OrdinalIgnoreCase))
        {
            return maxLength < 0 ? -1 : maxLength / 2;
        }

        if (dataType.Equals("varchar", StringComparison.OrdinalIgnoreCase)
            || dataType.Equals("char", StringComparison.OrdinalIgnoreCase))
        {
            return maxLength < 0 ? -1 : maxLength;
        }

        return null;
    }

    internal static int? NormalizeResultMaxLengthCharacters(int? maxLength, string? systemTypeName)
    {
        if (maxLength is null || string.IsNullOrWhiteSpace(systemTypeName))
        {
            return null;
        }

        if (systemTypeName.StartsWith("nvarchar", StringComparison.OrdinalIgnoreCase)
            || systemTypeName.StartsWith("nchar", StringComparison.OrdinalIgnoreCase)
            || systemTypeName.StartsWith("sysname", StringComparison.OrdinalIgnoreCase))
        {
            return maxLength < 0 ? -1 : maxLength / 2;
        }

        if (systemTypeName.StartsWith("varchar", StringComparison.OrdinalIgnoreCase)
            || systemTypeName.StartsWith("char", StringComparison.OrdinalIgnoreCase))
        {
            return maxLength < 0 ? -1 : maxLength;
        }

        return null;
    }

    internal static DescribeTablePreset BuildDescribeTablePreset(string? mode)
    {
        var normalized = string.IsNullOrWhiteSpace(mode)
            ? "shape"
            : mode.Trim().ToLowerInvariant();
        return normalized switch
        {
            "compact" or "summary" => new DescribeTablePreset("compact", false, false, false, false, false),
            "shape" => new DescribeTablePreset(normalized, false, false, false, false, false),
            "write_contract" => new DescribeTablePreset(normalized, false, true, true, true, false),
            "keys" => new DescribeTablePreset(normalized, true, true, true, false, false),
            "performance" => new DescribeTablePreset(normalized, true, false, false, false, false),
            "full" => new DescribeTablePreset(normalized, true, true, true, true, true, true),
            _ => throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Invalid describe_table mode.",
                mode,
                "Use compact, shape, write_contract, keys, performance, or full.")
        };
    }

    private static HashSet<string> GetConfigPatchLocatorColumns(TextSearchTargetOptions target)
    {
        return new[]
            {
                target.KeyColumn,
                target.NameColumn,
                target.ContentKindColumn,
                target.CreatedAtColumn,
                target.UpdatedAtColumn,
                target.CreatedByColumn,
                target.UpdatedByColumn
            }
            .Concat(target.LabelColumns)
            .Where(column => !string.IsNullOrWhiteSpace(column))
            .Select(column => column!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private object BuildConfigValueSummary(string? value, bool includeValue)
    {
        return new
        {
            isNull = value is null,
            length = value?.Length,
            sha256 = value is null ? null : ComputeSha256Hex(value),
            value = includeValue ? TruncateConfigValue(value) : null
        };
    }

    private string? TruncateConfigValue(string? value)
    {
        if (value is null || value.Length <= _options.Limits.MaxTextLength)
        {
            return value;
        }

        return string.Concat(value.AsSpan(0, _options.Limits.MaxTextLength), "...<truncated>");
    }

    internal static string AggregateDeploymentState(IEnumerable<string> states)
    {
        var values = states.Where(state => !string.IsNullOrWhiteSpace(state)).ToArray();
        if (values.Length == 0)
        {
            return "inconclusive";
        }

        if (values.Any(state => state.Equals("inconclusive", StringComparison.OrdinalIgnoreCase)))
        {
            return "inconclusive";
        }

        if (values.Any(state => state.Equals("definition_mismatch", StringComparison.OrdinalIgnoreCase)))
        {
            return "definition_mismatch";
        }

        if (values.All(state => state is "deployed" or "equivalent"))
        {
            return "deployed";
        }

        if (values.All(state => state.Equals("not_deployed", StringComparison.OrdinalIgnoreCase)))
        {
            return "not_deployed";
        }

        return "partially_deployed";
    }

    internal static Dictionary<string, object?> FinalizeTableComparisonResult(
        Dictionary<string, object?> result,
        bool includeDetails,
        string[]? fields,
        int? maxTotalTokens)
    {
        var requestedFields = fields?
            .Where(field => !string.IsNullOrWhiteSpace(field))
            .Select(field => field.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] essentialFields =
        [
            "schema",
            "name",
            "filePath",
            "status",
            "deploymentState",
            "equivalent",
            "staticValidationState",
            "warnings",
            "descriptionsCompared",
            "differenceCount",
            "differenceSummary",
            "diagnosticCount"
        ];
        var projected = requestedFields is null || requestedFields.Count == 0
            ? new Dictionary<string, object?>(result, StringComparer.OrdinalIgnoreCase)
            : result
                .Where(pair => essentialFields.Contains(pair.Key, StringComparer.OrdinalIgnoreCase)
                               || requestedFields.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var normalizedBudget = NormalizeDeploymentTokenBudget(maxTotalTokens);
        projected["includeDetailsRequested"] = includeDetails;
        projected["detailsIncluded"] = includeDetails
                                       && projected.Keys.Any(key => key is "local" or "target" or "differences" or "diagnostics" or "analysis");
        projected["maxTotalTokens"] = normalizedBudget;
        projected["truncated"] = false;
        projected["truncationReason"] = null;
        projected["omittedDifferenceCount"] = 0;

        var maxCharacters = normalizedBudget * 4;
        if (JsonSerializer.Serialize(projected, JsonResponse.Options).Length <= maxCharacters)
        {
            return projected;
        }

        string[] detailFields = ["local", "target", "differences", "diagnostics", "analysis"];
        var availableDetails = detailFields
            .Where(projected.ContainsKey)
            .ToDictionary(field => field, field => projected[field], StringComparer.OrdinalIgnoreCase);
        foreach (var detailField in detailFields)
        {
            projected.Remove(detailField);
        }

        var differences = availableDetails.TryGetValue("differences", out var rawDifferences)
            ? EnumerateDetailItems(rawDifferences)
            : [];
        var returnedDifferences = new List<object?>();
        foreach (var difference in differences)
        {
            var candidateDifferences = returnedDifferences.Append(difference).ToArray();
            projected["differences"] = candidateDifferences;
            projected["omittedDifferenceCount"] = differences.Count - candidateDifferences.Length;
            projected["detailsIncluded"] = true;
            projected["truncated"] = projected["omittedDifferenceCount"] is > 0;
            projected["truncationReason"] = projected["truncated"] is true ? "maxTotalTokens" : null;
            if (JsonSerializer.Serialize(projected, JsonResponse.Options).Length > maxCharacters)
            {
                projected.Remove("differences");
                projected["detailsIncluded"] = returnedDifferences.Count > 0;
                break;
            }

            returnedDifferences.Add(difference);
        }

        if (returnedDifferences.Count > 0)
        {
            projected["differences"] = returnedDifferences.ToArray();
        }

        projected["omittedDifferenceCount"] = differences.Count - returnedDifferences.Count;
        if (returnedDifferences.Count == differences.Count)
        {
            foreach (var detailField in new[] { "diagnostics", "analysis", "local", "target" })
            {
                if (!availableDetails.TryGetValue(detailField, out var detail))
                {
                    continue;
                }

                projected[detailField] = detail;
                if (JsonSerializer.Serialize(projected, JsonResponse.Options).Length > maxCharacters)
                {
                    projected.Remove(detailField);
                }
            }
        }

        var includedDetails = detailFields.Any(projected.ContainsKey);
        var omittedDetails = availableDetails.Keys.Any(field => !projected.ContainsKey(field))
                             || returnedDifferences.Count < differences.Count;
        projected["detailsIncluded"] = includedDetails;
        projected["truncated"] = omittedDetails;
        projected["truncationReason"] = omittedDetails ? "maxTotalTokens" : null;
        return projected;
    }

    private static List<object?> EnumerateDetailItems(object? value)
    {
        if (value is null || value is string)
        {
            return [];
        }

        if (value is JsonElement { ValueKind: JsonValueKind.Array } json)
        {
            return json.EnumerateArray().Select(item => (object?)item.Clone()).ToList();
        }

        if (value is System.Collections.IEnumerable enumerable)
        {
            return enumerable.Cast<object?>().ToList();
        }

        return [];
    }

    private static List<Dictionary<string, object?>> ProjectDeploymentItems(
        IEnumerable<Dictionary<string, object?>> items,
        string[]? fields)
    {
        var requested = fields?
            .Where(field => !string.IsNullOrWhiteSpace(field))
            .Select(field => field.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (requested is null || requested.Count == 0)
        {
            return items.Select(item => new Dictionary<string, object?>(item, StringComparer.OrdinalIgnoreCase)).ToList();
        }

        return items.Select(item => item
                .Where(pair => requested.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    internal static Dictionary<string, object?> BuildDeploymentErrorItem(
        string kind,
        string? schema,
        string? name,
        string? filePath,
        SqlMcpException exception)
    {
        var localMissing = exception.ErrorCode == ErrorCodes.LocalMissing;
        var item = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["kind"] = kind,
            ["schema"] = schema,
            ["name"] = name,
            ["filePath"] = filePath,
            ["status"] = localMissing ? "local_missing" : "error",
            ["deploymentState"] = exception.ErrorCode == ErrorCodes.ObjectNotFound ? "not_deployed" : "inconclusive",
            ["staticValidationState"] = "error",
            ["warnings"] = Array.Empty<string>(),
            ["errorCode"] = exception.ErrorCode,
            ["error"] = exception.Message
        };
        AddConnectionDiagnostic(item, exception);
        return item;
    }

    private static void AddConnectionDiagnostic(Dictionary<string, object?> item, SqlMcpException error)
    {
        if (error.ErrorDetails is not SqlConnectionFailure failure) return;
        item["sqlErrorNumber"] = error.SqlErrorNumber;
        item["errorDetails"] = failure;
        item["hint"] = error.Hint;
    }

    private static string? GetJsonString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static object? GetJsonProperty(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) ? property.Clone() : null;
    }

    private static DeploymentBudgetResult ApplyDeploymentTokenBudget(
        IReadOnlyList<Dictionary<string, object?>> items,
        int? maxTotalTokens)
    {
        var maxCharacters = NormalizeDeploymentTokenBudget(maxTotalTokens) * 4;
        var selected = new List<(int Index, Dictionary<string, object?> Item)>();
        var usedCharacters = 0;
        foreach (var candidate in items
                     .Select((item, index) => new { Item = item, Index = index })
                     .OrderBy(candidate => string.Equals(
                         candidate.Item.GetValueOrDefault("deploymentState")?.ToString(),
                         "equivalent",
                         StringComparison.OrdinalIgnoreCase))
                     .ThenBy(candidate => candidate.Index))
        {
            var item = candidate.Item;
            var length = JsonSerializer.Serialize(item, JsonResponse.Options).Length;
            if (length > maxCharacters - usedCharacters)
            {
                item = MinimizeDeploymentItem(item);
                length = JsonSerializer.Serialize(item, JsonResponse.Options).Length;
            }

            if (length > maxCharacters - usedCharacters)
            {
                continue;
            }

            selected.Add((candidate.Index, item));
            usedCharacters += length;
        }

        return new DeploymentBudgetResult(
            selected.OrderBy(item => item.Index).Select(item => item.Item).ToList(),
            selected.Count != items.Count);
    }

    private static Dictionary<string, object?> MinimizeDeploymentItem(Dictionary<string, object?> item)
    {
        string[] essentialFields =
        [
            "deploymentOrder",
            "kind",
            "schema",
            "name",
            "filePath",
            "status",
            "deploymentState",
            "staticValidationState",
            "warnings",
            "summary",
            "errorCode",
            "error"
        ];
        return item
            .Where(pair => essentialFields.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
    }

    private static int NormalizeDeploymentTokenBudget(int? requested) => Math.Clamp(requested ?? 4000, 512, 50_000);

    private static bool IsValidTextSearchTarget(TextSearchTargetOptions target)
    {
        return !string.IsNullOrWhiteSpace(target.Schema)
               && !string.IsNullOrWhiteSpace(target.Table)
               && !string.IsNullOrWhiteSpace(target.TextColumn)
               && IsSafeIdentifier(target.Schema)
               && IsSafeIdentifier(target.Table)
               && IsSafeIdentifier(target.TextColumn)
               && (string.IsNullOrWhiteSpace(target.KeyColumn) || IsSafeIdentifier(target.KeyColumn))
               && (string.IsNullOrWhiteSpace(target.NameColumn) || IsSafeIdentifier(target.NameColumn))
               && target.LabelColumns.All(IsSafeIdentifier)
               && (string.IsNullOrWhiteSpace(target.CreatedAtColumn) || IsSafeIdentifier(target.CreatedAtColumn))
               && (string.IsNullOrWhiteSpace(target.UpdatedAtColumn) || IsSafeIdentifier(target.UpdatedAtColumn))
               && (string.IsNullOrWhiteSpace(target.CreatedByColumn) || IsSafeIdentifier(target.CreatedByColumn))
               && (string.IsNullOrWhiteSpace(target.UpdatedByColumn) || IsSafeIdentifier(target.UpdatedByColumn))
               && (string.IsNullOrWhiteSpace(target.ContentKindColumn) || IsSafeIdentifier(target.ContentKindColumn));
    }

    private static bool IsSafeIdentifier(string value)
    {
        return value.Length is > 0 and <= 128
               && value.All(character => char.IsLetterOrDigit(character) || character == '_' || character == '#');
    }

    private static string QuoteIdentifier(string identifier)
    {
        return $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";
    }

    private static string BuildNullableTextColumnExpression(string? column)
    {
        return string.IsNullOrWhiteSpace(column)
            ? "CONVERT(NVARCHAR(4000), NULL)"
            : $"CONVERT(NVARCHAR(4000), {QuoteIdentifier(column!)})";
    }

    private static string BuildOptionalSelectList(IReadOnlyList<string> selectItems)
    {
        return selectItems.Count == 0
            ? string.Empty
            : string.Join(
                Environment.NewLine,
                selectItems.Select(item => $"                           {item},"));
    }

    internal static string? FindUsableColumn(
        TextSearchTargetOptions target,
        IReadOnlyDictionary<string, HashSet<string>> columnLookup)
    {
        if (!columnLookup.TryGetValue(BuildTargetKey(target.Schema, target.Table), out var columns))
        {
            return null;
        }

        return UsableColumnCandidates.FirstOrDefault(columns.Contains);
    }

    private static string BuildUsableStateExpression(string? usableColumn)
    {
        if (string.IsNullOrWhiteSpace(usableColumn))
        {
            return "CONVERT(INT, NULL)";
        }

        var value = BuildNullableTextColumnExpression(usableColumn);
        var normalized = $"UPPER(LTRIM(RTRIM({value})))";
        return $"""
               CASE
                   WHEN TRY_CONVERT(INT, {value}) = 1 THEN 1
                   WHEN {normalized} IN (N'TRUE', N'Y', N'YES', N'ON', N'ENABLE', N'ENABLED', N'ACTIVE', N'是', N'启用', N'有效') THEN 1
                   WHEN TRY_CONVERT(INT, {value}) = 0 THEN 0
                   WHEN {normalized} IN (N'FALSE', N'N', N'NO', N'OFF', N'DISABLE', N'DISABLED', N'INACTIVE', N'否', N'停用', N'无效') THEN 0
                   ELSE NULL
               END
               """;
    }

    private static string BuildTextSearchOrderBy(TextSearchTargetOptions target, string? usableColumn)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(usableColumn))
        {
            parts.Add("usable_state DESC");
        }

        if (!string.IsNullOrWhiteSpace(target.NameColumn))
        {
            parts.Add(QuoteIdentifier(target.NameColumn!));
            return string.Join(", ", parts);
        }

        if (!string.IsNullOrWhiteSpace(target.KeyColumn))
        {
            parts.Add(QuoteIdentifier(target.KeyColumn!));
            return string.Join(", ", parts);
        }

        if (!string.IsNullOrWhiteSpace(target.UpdatedAtColumn))
        {
            parts.Add($"{QuoteIdentifier(target.UpdatedAtColumn!)} DESC");
            return string.Join(", ", parts);
        }

        parts.Add("(SELECT NULL)");
        return string.Join(", ", parts);
    }

    private static object BuildTextSearchTargetSummary(TextSearchTargetOptions target, string? usableColumn)
    {
        return new
        {
            target.Profile,
            target.Schema,
            target.Table,
            target.TextColumn,
            target.KeyColumn,
            target.NameColumn,
            target.LabelColumns,
            target.CreatedAtColumn,
            target.UpdatedAtColumn,
            target.CreatedByColumn,
            target.UpdatedByColumn,
            target.ContentKind,
            target.ContentKindColumn,
            usableColumn,
            searchableColumns = BuildTextSearchMatchColumnNames(target)
        };
    }

    private static TextSearchQueryColumn[] BuildTextSearchQueryColumns(
        TextSearchTargetOptions target,
        string textExpression,
        string keyExpression,
        string nameExpression)
    {
        var columns = new List<TextSearchQueryColumn>
        {
            new(target.TextColumn, "text", textExpression)
        };

        if (!string.IsNullOrWhiteSpace(target.NameColumn))
        {
            columns.Add(new(target.NameColumn!, "name", nameExpression));
        }

        foreach (var column in target.LabelColumns)
        {
            columns.Add(new(column, "label", BuildNullableTextColumnExpression(column)));
        }

        if (!string.IsNullOrWhiteSpace(target.KeyColumn))
        {
            columns.Add(new(target.KeyColumn!, "key", keyExpression));
        }

        return columns
            .GroupBy(column => column.Column, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }

    private static string[] BuildTextSearchMatchColumnNames(TextSearchTargetOptions target)
    {
        return BuildTextSearchQueryColumns(
                target,
                QuoteIdentifier(target.TextColumn),
                string.IsNullOrWhiteSpace(target.KeyColumn) ? string.Empty : QuoteIdentifier(target.KeyColumn!),
                string.IsNullOrWhiteSpace(target.NameColumn) ? string.Empty : QuoteIdentifier(target.NameColumn!))
            .Select(column => column.Column)
            .ToArray();
    }

    private static TextSearchLabelValue[] BuildTextSearchLabelValues(
        SqlDataReader reader,
        IReadOnlyList<string> labelColumns)
    {
        return labelColumns
            .Select((column, index) => new TextSearchLabelValue(column, reader.GetNullableString($"label_{index}")))
            .ToArray();
    }

    private static object[] BuildTextSearchLabels(IReadOnlyList<TextSearchLabelValue> labels)
    {
        return labels
            .Where(label => !string.IsNullOrWhiteSpace(label.Value))
            .Select(label => new
            {
                column = label.Column,
                value = label.Value
            })
            .Cast<object>()
            .ToArray();
    }

    private static TextSearchMatchInput[] BuildTextSearchMatchInputs(
        TextSearchTargetOptions target,
        string? keyValue,
        string? nameValue,
        IReadOnlyList<TextSearchLabelValue> labels,
        string textValue)
    {
        var inputs = new List<TextSearchMatchInput>
        {
            new(target.TextColumn, "text", textValue)
        };

        if (!string.IsNullOrWhiteSpace(target.NameColumn))
        {
            inputs.Add(new(target.NameColumn!, "name", nameValue));
        }

        inputs.AddRange(labels.Select(label => new TextSearchMatchInput(label.Column, "label", label.Value)));

        if (!string.IsNullOrWhiteSpace(target.KeyColumn))
        {
            inputs.Add(new(target.KeyColumn!, "key", keyValue));
        }

        return inputs.ToArray();
    }

    internal static TextSearchMatch? FindTextSearchMatch(
        IReadOnlyList<string> terms,
        IReadOnlyList<TextSearchMatchInput> inputs)
    {
        foreach (var term in terms.Where(term => !string.IsNullOrWhiteSpace(term)))
        {
            foreach (var input in inputs)
            {
                if (string.IsNullOrEmpty(input.Value))
                {
                    continue;
                }

                var index = input.Value.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                if (index >= 0)
                {
                    return new TextSearchMatch(
                        input.Column,
                        input.Kind,
                        term,
                        index + 1,
                        term.Length,
                        input.Value);
                }
            }
        }

        return null;
    }

    internal static string BuildTextSearchSnippet(string text, int matchStart, int matchLength, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var normalizedMaxLength = Math.Clamp(maxLength, 20, 4000);
        var zeroBasedStart = Math.Clamp(matchStart - 1, 0, text.Length - 1);
        var before = normalizedMaxLength / 3;
        var start = Math.Max(0, zeroBasedStart - before);
        var length = Math.Min(normalizedMaxLength, text.Length - start);
        var snippet = text.Substring(start, length);
        return NormalizeSnippet(snippet);
    }

    internal static object BuildContentKindInfo(
        string? configuredKind,
        string? contentKindColumn,
        string? contentKindValue,
        string textSample)
    {
        var configured = NullIfWhiteSpace(configuredKind);
        var columnValue = NullIfWhiteSpace(contentKindValue);
        var detected = DetectContentKind(textSample);
        return new
        {
            effective = configured ?? columnValue ?? detected,
            configured,
            column = NullIfWhiteSpace(contentKindColumn),
            columnValue,
            detected
        };
    }

    internal static string DetectContentKind(string text)
    {
        var sample = text.Trim();
        if (sample.Length == 0)
        {
            return "text";
        }

        if ((sample.StartsWith('{') && sample.EndsWith('}'))
            || (sample.StartsWith('[') && sample.EndsWith(']')))
        {
            return "json";
        }

        if (sample.StartsWith('<'))
        {
            return sample.Contains("<html", StringComparison.OrdinalIgnoreCase)
                ? "html"
                : "xml";
        }

        if (Regex.IsMatch(sample, @"\b(SELECT|WITH|INSERT|UPDATE|DELETE|MERGE|EXEC|FROM|JOIN|WHERE)\b", RegexOptions.IgnoreCase))
        {
            return "sql";
        }

        if (Regex.IsMatch(sample, @"\b(function|const|let|var|return|async|await)\b|=>|\$\(", RegexOptions.IgnoreCase))
        {
            return "javascript";
        }

        return "text";
    }

    private static string? NullIfWhiteSpace(string? text)
    {
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static IEnumerable<string> GetConfiguredTextSearchColumns(TextSearchTargetOptions target)
    {
        yield return target.TextColumn;
        foreach (var column in new[]
                 {
                     target.KeyColumn,
                     target.NameColumn,
                     target.CreatedAtColumn,
                     target.UpdatedAtColumn,
                     target.CreatedByColumn,
                     target.UpdatedByColumn,
                     target.ContentKindColumn
                 })
        {
            if (!string.IsNullOrWhiteSpace(column))
            {
                yield return column!;
            }
        }

        foreach (var column in target.LabelColumns)
        {
            yield return column;
        }
    }

    private static string BuildTargetKey(string schema, string table)
    {
        return $"{schema}.{table}";
    }

    private static string NormalizeSnippet(string text)
    {
        return string.Join(" ", text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
    }

    private static string ComputeSha256Hex(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string BuildSnippet(string definition, string keyword)
    {
        if (string.IsNullOrEmpty(definition))
        {
            return string.Empty;
        }

        var compact = string.Join(" ", definition.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
        var index = compact.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return compact.Length <= 240 ? compact : string.Concat(compact.AsSpan(0, 240), "...");
        }

        var start = Math.Max(0, index - 100);
        var length = Math.Min(240, compact.Length - start);
        var prefix = start > 0 ? "..." : string.Empty;
        var suffix = start + length < compact.Length ? "..." : string.Empty;
        return string.Concat(prefix, compact.AsSpan(start, length), suffix);
    }

    internal static ShowplanSummary SummarizeShowplanXml(IReadOnlyList<string> plans)
    {
        var statementCount = 0;
        var estimatedTotalSubtreeCost = 0m;
        var operators = new List<ShowplanOperatorSummary>();
        var missingIndexes = new List<ShowplanMissingIndex>();
        var warnings = new List<ShowplanWarningSummary>();
        var statements = new List<ShowplanStatementSummary>();
        var memoryGrants = new List<ShowplanMemoryGrantNode>();
        var parseErrors = new List<string>();
        var implicitConversionCount = 0;
        var columnSideImplicitConversionCount = 0;
        var seekPreservingImplicitConversionCount = 0;

        foreach (var plan in plans.Where(plan => !string.IsNullOrWhiteSpace(plan)))
        {
            XDocument document;
            try
            {
                document = XDocument.Parse(plan, LoadOptions.None);
            }
            catch (Exception ex) when (ex is System.Xml.XmlException or InvalidOperationException)
            {
                parseErrors.Add(ex.Message);
                continue;
            }

            if (document.Root is null)
            {
                parseErrors.Add("Showplan XML document has no root element.");
                continue;
            }

            var statementNodes = DescendantsByLocalName(document.Root, "StmtSimple").ToArray();
            statementCount += statementNodes.Length == 0 ? 1 : statementNodes.Length;
            foreach (var statement in statementNodes)
            {
                estimatedTotalSubtreeCost += ReadDecimalAttribute(statement, "StatementSubTreeCost") ?? 0m;
            }

            statements.AddRange(ReadShowplanStatements(document.Root, statements.Count + 1));
            memoryGrants.AddRange(DescendantsByLocalName(document.Root, "MemoryGrantInfo").Select(ReadShowplanMemoryGrant));
            var rootOperators = DescendantsByLocalName(document.Root, "RelOp")
                .Select(ReadShowplanOperator)
                .ToArray();
            operators.AddRange(rootOperators);
            missingIndexes.AddRange(ReadMissingIndexes(document.Root));
            warnings.AddRange(ReadShowplanWarnings(document.Root));
            var conversionCounts = ReadImplicitConversionCounts(document.Root);
            implicitConversionCount += conversionCounts.TotalCount;
            columnSideImplicitConversionCount += conversionCounts.ColumnSideCount;
            seekPreservingImplicitConversionCount += conversionCounts.SeekPreservingCount;
        }

        if (statementCount == 0 && parseErrors.Count == 0)
        {
            statementCount = plans.Count;
        }

        var counts = new ShowplanOperatorCounts(
            operators.Count(operatorSummary => IsScanOperator(operatorSummary.PhysicalOp)),
            operators.Count(operatorSummary => ContainsOperator(operatorSummary.PhysicalOp, "Key Lookup")),
            operators.Count(operatorSummary => ContainsOperator(operatorSummary.PhysicalOp, "Sort")),
            operators.Count(operatorSummary => ContainsOperator(operatorSummary.PhysicalOp, "Hash Match")),
            operators.Count(operatorSummary => ContainsOperator(operatorSummary.PhysicalOp, "Parallelism")),
            missingIndexes.Count,
            implicitConversionCount,
            columnSideImplicitConversionCount,
            seekPreservingImplicitConversionCount,
            warnings.Count);
        var warningCounts = BuildShowplanWarningCounts(warnings);
        var memoryGrantSummary = BuildShowplanMemoryGrantSummary(memoryGrants);

        return new ShowplanSummary(
            statementCount,
            estimatedTotalSubtreeCost,
            counts,
            BuildShowplanRisks(counts, warningCounts, memoryGrantSummary, statements),
            statements
                .OrderByDescending(statement => statement.EstimatedSubtreeCost ?? 0m)
                .ThenBy(statement => statement.Ordinal)
                .Take(10)
                .ToArray(),
            memoryGrantSummary,
            warningCounts,
            operators
                .Where(operatorSummary => operatorSummary.EstimatedSubtreeCost is not null)
                .OrderByDescending(operatorSummary => operatorSummary.EstimatedSubtreeCost)
                .ThenBy(operatorSummary => operatorSummary.NodeId)
                .Take(10)
                .ToArray(),
            missingIndexes
                .OrderByDescending(index => index.Impact)
                .Take(10)
                .ToArray(),
            warnings.Take(20).ToArray(),
            parseErrors.ToArray());
    }

    private static ShowplanRisk[] BuildShowplanRisks(
        ShowplanOperatorCounts counts,
        ShowplanWarningCounts warningCounts,
        ShowplanMemoryGrantSummary memoryGrant,
        IReadOnlyList<ShowplanStatementSummary> statements)
    {
        var risks = new List<ShowplanRisk>();

        if (counts.MissingIndexCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "missing_index",
                "high",
                $"Plan reports {counts.MissingIndexCount} missing index suggestion(s).",
                "Review the suggested keys/includes against workload and write cost before creating indexes."));
        }

        if (counts.ImplicitConversionCount > 0)
        {
            var isHighRisk = warningCounts.PlanAffectingConvertCount > 0
                             || counts.ColumnSideImplicitConversionCount > 0;
            var preservesSeeks = !isHighRisk
                                 && counts.SeekPreservingImplicitConversionCount == counts.ImplicitConversionCount;
            risks.Add(new ShowplanRisk(
                "implicit_conversion",
                isHighRisk ? "high" : preservesSeeks ? "info" : "medium",
                isHighRisk
                    ? $"Plan reports {counts.ImplicitConversionCount} implicit conversion(s), including a column-side or plan-affecting conversion."
                    : preservesSeeks
                        ? $"Plan reports {counts.ImplicitConversionCount} non-plan-affecting implicit conversion(s) while retaining index seek operators."
                        : $"Plan reports {counts.ImplicitConversionCount} implicit conversion(s) without a column-side or PlanAffectingConvert signal.",
                isHighRisk
                    ? "Align parameter, variable, and indexed-column data types; column-side conversions can block seeks or distort estimates."
                    : preservesSeeks
                        ? "Treat this as informational unless runtime evidence shows regressions; the estimated plan still preserves index seeks."
                        : "Review the converted expression and runtime plan before changing types; no direct seek-blocking signal was detected."));
        }

        if (counts.ScanCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "scan",
                "medium",
                $"Plan contains {counts.ScanCount} scan operator(s).",
                "Validate expected selectivity; add predicates or indexes only when the scan is not intentional."));
        }

        if (counts.KeyLookupCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "key_lookup",
                "medium",
                $"Plan contains {counts.KeyLookupCount} key lookup operator(s).",
                "If lookups run many times, consider covering needed columns in an existing index."));
        }

        if (counts.SortCount + counts.HashMatchCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "sort_or_hash",
                "medium",
                $"Plan contains {counts.SortCount} sort and {counts.HashMatchCount} hash match operator(s).",
                "Check memory grant, row estimates, and whether join/order keys can be supported by indexes."));
        }

        if (counts.WarningCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "warning",
                "medium",
                $"Plan contains {counts.WarningCount} warning node(s).",
                "Inspect warnings for spills, no-join-predicate, cardinality, or conversion issues."));
        }

        if (warningCounts.SpillToTempDbCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "spill_to_tempdb",
                "high",
                $"Plan reports {warningCounts.SpillToTempDbCount} spill-to-tempdb warning(s).",
                "Check memory grant, row estimates, sort/hash operators, and whether supporting indexes can reduce spill risk."));
        }

        if (warningCounts.NoJoinPredicateCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "no_join_predicate",
                "high",
                $"Plan reports {warningCounts.NoJoinPredicateCount} no-join-predicate warning(s).",
                "Verify join conditions; accidental cross joins can explode row counts."));
        }

        var earlyAbortCount = statements.Count(statement => !string.IsNullOrWhiteSpace(statement.OptimizationEarlyAbortReason));
        if (earlyAbortCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "optimizer_early_abort",
                "medium",
                $"Plan reports {earlyAbortCount} statement(s) with optimizer early-abort reason.",
                "Inspect optimizationEarlyAbortReason; timeout or memory-limit reasons can mean the chosen plan is not fully optimized."));
        }

        if ((memoryGrant.MaxSerialDesiredMemoryKb ?? 0) >= 102_400
            || (memoryGrant.MaxDesiredMemoryKb ?? 0) >= 102_400
            || (memoryGrant.MaxRequestedMemoryKb ?? 0) >= 102_400)
        {
            risks.Add(new ShowplanRisk(
                "large_memory_grant",
                "medium",
                "Plan has a large estimated memory grant.",
                "Review sort/hash operators, estimated rows, and available indexes; large grants can reduce concurrency."));
        }

        if (counts.ParallelismCount > 0)
        {
            risks.Add(new ShowplanRisk(
                "parallelism",
                "info",
                $"Plan contains {counts.ParallelismCount} parallelism operator(s).",
                "Parallelism is not necessarily bad; review only if the query is unexpectedly expensive or blocking."));
        }

        return risks.ToArray();
    }

    private static IEnumerable<ShowplanStatementSummary> ReadShowplanStatements(XElement root, int startingOrdinal)
    {
        var ordinal = startingOrdinal;
        foreach (var statement in DescendantsByLocalName(root, "StmtSimple"))
        {
            yield return new ShowplanStatementSummary(
                ordinal++,
                TruncateShowplanText(ReadAttribute(statement, "StatementText"), 500),
                ReadAttribute(statement, "StatementType"),
                ReadDecimalAttribute(statement, "StatementSubTreeCost"),
                ReadDecimalAttribute(statement, "StatementEstRows"),
                ReadAttribute(statement, "StatementOptmLevel"),
                ReadAttribute(statement, "StatementOptmEarlyAbortReason"),
                ReadAttribute(statement, "NonParallelPlanReason"),
                ReadAttribute(statement, "CardinalityEstimationModelVersion"));
        }
    }

    private static ShowplanImplicitConversionCounts ReadImplicitConversionCounts(XElement root)
    {
        var planAffectingCount = DescendantsByLocalName(root, "PlanAffectingConvert").Count();
        var convertNodes = DescendantsByLocalName(root, "Convert")
            .Where(element =>
                string.Equals(ReadAttribute(element, "Implicit"), "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ReadAttribute(element, "Implicit"), "true", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        XElement[] conversionNodes;
        if (convertNodes.Length > 0)
        {
            conversionNodes = convertNodes;
        }
        else
        {
            conversionNodes = DescendantsByLocalName(root, "ScalarOperator")
                .Where(element => (ReadAttribute(element, "ScalarString") ?? string.Empty)
                    .Contains("CONVERT_IMPLICIT", StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }

        var columnSideCount = conversionNodes.Count(HasTableBackedColumnReference);
        var seekPreservingCount = conversionNodes.Count(element =>
            !HasTableBackedColumnReference(element)
            && element.Ancestors()
                .Where(ancestor => ancestor.Name.LocalName.Equals("RelOp", StringComparison.Ordinal))
                .Select(ancestor => ReadAttribute(ancestor, "PhysicalOp"))
                .Any(physicalOp => ContainsOperator(physicalOp, "Seek")));
        return new ShowplanImplicitConversionCounts(
            Math.Max(planAffectingCount, conversionNodes.Length),
            columnSideCount,
            seekPreservingCount);
    }

    private static bool HasTableBackedColumnReference(XElement element)
    {
        return element.Descendants()
            .Where(descendant => descendant.Name.LocalName.Equals("ColumnReference", StringComparison.Ordinal))
            .Any(column =>
                !string.IsNullOrWhiteSpace(ReadAttribute(column, "Table"))
                || !string.IsNullOrWhiteSpace(ReadAttribute(column, "Schema"))
                || !string.IsNullOrWhiteSpace(ReadAttribute(column, "Database")));
    }

    private static ShowplanMemoryGrantNode ReadShowplanMemoryGrant(XElement element)
    {
        return new ShowplanMemoryGrantNode(
            ReadLongAttribute(element, "SerialRequiredMemory"),
            ReadLongAttribute(element, "SerialDesiredMemory"),
            ReadLongAttribute(element, "RequiredMemory"),
            ReadLongAttribute(element, "DesiredMemory"),
            ReadLongAttribute(element, "RequestedMemory"),
            ReadLongAttribute(element, "GrantedMemory"),
            ReadLongAttribute(element, "MaxUsedMemory"),
            ReadAttribute(element, "IsMemoryGrantFeedbackAdjusted"));
    }

    private static ShowplanMemoryGrantSummary BuildShowplanMemoryGrantSummary(
        IReadOnlyList<ShowplanMemoryGrantNode> grants)
    {
        return new ShowplanMemoryGrantSummary(
            grants.Count,
            MaxOrNull(grants.Select(grant => grant.SerialRequiredMemoryKb)),
            MaxOrNull(grants.Select(grant => grant.SerialDesiredMemoryKb)),
            MaxOrNull(grants.Select(grant => grant.RequiredMemoryKb)),
            MaxOrNull(grants.Select(grant => grant.DesiredMemoryKb)),
            MaxOrNull(grants.Select(grant => grant.RequestedMemoryKb)),
            MaxOrNull(grants.Select(grant => grant.GrantedMemoryKb)),
            MaxOrNull(grants.Select(grant => grant.MaxUsedMemoryKb)),
            grants
                .Select(grant => grant.IsMemoryGrantFeedbackAdjusted)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray());
    }

    private static ShowplanWarningCounts BuildShowplanWarningCounts(IReadOnlyList<ShowplanWarningSummary> warnings)
    {
        return new ShowplanWarningCounts(
            warnings.Sum(warning => CountWarningDetails(warning, "SpillToTempDb")),
            warnings.Sum(warning => CountWarningDetails(warning, "PlanAffectingConvert")),
            warnings.Sum(warning => CountWarningDetails(warning, "ColumnsWithNoStatistics")),
            warnings.Sum(warning => warning.Details.Count(detail => detail.Contains("NoJoinPredicate", StringComparison.OrdinalIgnoreCase))));
    }

    private static int CountWarningDetails(ShowplanWarningSummary warning, string token)
    {
        return warning.Details.Count(detail => detail.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    private static long? MaxOrNull(IEnumerable<long?> values)
    {
        var present = values.Where(value => value is not null).Select(value => value!.Value).ToArray();
        return present.Length == 0 ? null : present.Max();
    }

    private static string? TruncateShowplanText(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        return text.Length <= maxLength
            ? text
            : string.Concat(text.AsSpan(0, maxLength), "...<truncated>");
    }

    private static ShowplanOperatorSummary ReadShowplanOperator(XElement element)
    {
        var objectRef = ReadShowplanObject(element);
        return new ShowplanOperatorSummary(
            ReadIntAttribute(element, "NodeId"),
            ReadAttribute(element, "PhysicalOp"),
            ReadAttribute(element, "LogicalOp"),
            ReadDecimalAttribute(element, "EstimatedTotalSubtreeCost"),
            ReadDecimalAttribute(element, "EstimateRows"),
            objectRef);
    }

    private static ShowplanObjectReference? ReadShowplanObject(XElement element)
    {
        var objectElement = DescendantsByLocalName(element, "Object").FirstOrDefault();
        if (objectElement is null)
        {
            return null;
        }

        var database = ReadAttribute(objectElement, "Database");
        var schema = ReadAttribute(objectElement, "Schema");
        var table = ReadAttribute(objectElement, "Table");
        var index = ReadAttribute(objectElement, "Index");
        return database is null && schema is null && table is null && index is null
            ? null
            : new ShowplanObjectReference(database, schema, table, index);
    }

    private static IEnumerable<ShowplanMissingIndex> ReadMissingIndexes(XElement root)
    {
        foreach (var missingIndex in DescendantsByLocalName(root, "MissingIndex"))
        {
            var group = missingIndex.Ancestors()
                .FirstOrDefault(element => element.Name.LocalName.Equals("MissingIndexGroup", StringComparison.Ordinal));
            yield return new ShowplanMissingIndex(
                ReadAttribute(missingIndex, "Database"),
                ReadAttribute(missingIndex, "Schema"),
                ReadAttribute(missingIndex, "Table"),
                group is null ? null : ReadDecimalAttribute(group, "Impact"),
                ReadMissingIndexColumns(missingIndex, "EQUALITY"),
                ReadMissingIndexColumns(missingIndex, "INEQUALITY"),
                ReadMissingIndexColumns(missingIndex, "INCLUDE"));
        }
    }

    private static string[] ReadMissingIndexColumns(XElement missingIndex, string usage)
    {
        return DescendantsByLocalName(missingIndex, "ColumnGroup")
            .Where(group => string.Equals(ReadAttribute(group, "Usage"), usage, StringComparison.OrdinalIgnoreCase))
            .SelectMany(group => DescendantsByLocalName(group, "Column"))
            .Select(column => ReadAttribute(column, "Name"))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IEnumerable<ShowplanWarningSummary> ReadShowplanWarnings(XElement root)
    {
        foreach (var warning in DescendantsByLocalName(root, "Warnings"))
        {
            var details = new List<string>();
            details.AddRange(warning.Attributes()
                .Where(attribute => !string.IsNullOrWhiteSpace(attribute.Value))
                .Select(attribute => $"{attribute.Name.LocalName}={attribute.Value}"));

            details.AddRange(warning.Descendants()
                .Where(element => element.Name.LocalName is "PlanAffectingConvert" or "SpillToTempDb" or "ColumnsWithNoStatistics")
                .Select(ReadWarningDetail));

            var relOp = warning.Ancestors()
                .FirstOrDefault(element => element.Name.LocalName.Equals("RelOp", StringComparison.Ordinal));
            yield return new ShowplanWarningSummary(
                relOp is null ? null : ReadIntAttribute(relOp, "NodeId"),
                relOp is null ? null : ReadAttribute(relOp, "PhysicalOp"),
                details.Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToArray());
        }
    }

    private static string ReadWarningDetail(XElement element)
    {
        var attributes = string.Join(
            ", ",
            element.Attributes()
                .Where(attribute => !string.IsNullOrWhiteSpace(attribute.Value))
                .Select(attribute => $"{attribute.Name.LocalName}={attribute.Value}"));
        return string.IsNullOrWhiteSpace(attributes)
            ? element.Name.LocalName
            : $"{element.Name.LocalName}: {attributes}";
    }

    private static IEnumerable<XElement> DescendantsByLocalName(XContainer root, string localName)
    {
        return root.Descendants()
            .Where(element => element.Name.LocalName.Equals(localName, StringComparison.Ordinal));
    }

    private static string? ReadAttribute(XElement element, string attributeName)
    {
        return element.Attributes()
            .FirstOrDefault(attribute => attribute.Name.LocalName.Equals(attributeName, StringComparison.Ordinal))
            ?.Value;
    }

    private static int? ReadIntAttribute(XElement element, string attributeName)
    {
        return int.TryParse(
            ReadAttribute(element, attributeName),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var value)
            ? value
            : null;
    }

    private static decimal? ReadDecimalAttribute(XElement element, string attributeName)
    {
        return decimal.TryParse(
            ReadAttribute(element, attributeName),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out var value)
            ? value
            : null;
    }

    private static long? ReadLongAttribute(XElement element, string attributeName)
    {
        return long.TryParse(
            ReadAttribute(element, attributeName),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var value)
            ? value
            : null;
    }

    private static bool IsScanOperator(string? physicalOp)
    {
        return ContainsOperator(physicalOp, "Scan")
               && !ContainsOperator(physicalOp, "Constant Scan");
    }

    private static bool ContainsOperator(string? physicalOp, string token)
    {
        return physicalOp?.Contains(token, StringComparison.OrdinalIgnoreCase) == true;
    }

    internal sealed record ShowplanSummary(
        int StatementCount,
        decimal EstimatedTotalSubtreeCost,
        ShowplanOperatorCounts OperatorCounts,
        ShowplanRisk[] Risks,
        ShowplanStatementSummary[] Statements,
        ShowplanMemoryGrantSummary MemoryGrant,
        ShowplanWarningCounts WarningCounts,
        ShowplanOperatorSummary[] ExpensiveOperators,
        ShowplanMissingIndex[] MissingIndexes,
        ShowplanWarningSummary[] Warnings,
        string[] ParseErrors);

    internal sealed record ShowplanOperatorCounts(
        int ScanCount,
        int KeyLookupCount,
        int SortCount,
        int HashMatchCount,
        int ParallelismCount,
        int MissingIndexCount,
        int ImplicitConversionCount,
        int ColumnSideImplicitConversionCount,
        int SeekPreservingImplicitConversionCount,
        int WarningCount);

    private sealed record ShowplanImplicitConversionCounts(
        int TotalCount,
        int ColumnSideCount,
        int SeekPreservingCount);

    internal sealed record ShowplanRisk(
        string Code,
        string Severity,
        string Message,
        string Hint);

    internal sealed record ShowplanStatementSummary(
        int Ordinal,
        string? StatementText,
        string? StatementType,
        decimal? EstimatedSubtreeCost,
        decimal? EstimatedRows,
        string? OptimizationLevel,
        string? OptimizationEarlyAbortReason,
        string? NonParallelPlanReason,
        string? CardinalityEstimationModelVersion);

    internal sealed record ShowplanMemoryGrantSummary(
        int GrantNodeCount,
        long? MaxSerialRequiredMemoryKb,
        long? MaxSerialDesiredMemoryKb,
        long? MaxRequiredMemoryKb,
        long? MaxDesiredMemoryKb,
        long? MaxRequestedMemoryKb,
        long? MaxGrantedMemoryKb,
        long? MaxUsedMemoryKb,
        string[] FeedbackAdjustments);

    private sealed record ShowplanMemoryGrantNode(
        long? SerialRequiredMemoryKb,
        long? SerialDesiredMemoryKb,
        long? RequiredMemoryKb,
        long? DesiredMemoryKb,
        long? RequestedMemoryKb,
        long? GrantedMemoryKb,
        long? MaxUsedMemoryKb,
        string? IsMemoryGrantFeedbackAdjusted);

    internal sealed record ShowplanWarningCounts(
        int SpillToTempDbCount,
        int PlanAffectingConvertCount,
        int ColumnsWithNoStatisticsCount,
        int NoJoinPredicateCount);

    internal sealed record ShowplanOperatorSummary(
        int? NodeId,
        string? PhysicalOp,
        string? LogicalOp,
        decimal? EstimatedSubtreeCost,
        decimal? EstimatedRows,
        ShowplanObjectReference? Object);

    internal sealed record ShowplanObjectReference(
        string? Database,
        string? Schema,
        string? Table,
        string? Index);

    internal sealed record ShowplanMissingIndex(
        string? Database,
        string? Schema,
        string? Table,
        decimal? Impact,
        string[] EqualityColumns,
        string[] InequalityColumns,
        string[] IncludeColumns);

    internal sealed record ShowplanWarningSummary(
        int? NodeId,
        string? PhysicalOp,
        string[] Details);

    private sealed record TextSearchTargetValidation(
        string Profile,
        string Schema,
        string Table,
        string TextColumn,
        bool Ok,
        bool TableExists,
        bool IdentifierConfigOk,
        string[] ConfiguredColumns,
        string[] MissingColumns,
        string? Hint);

    internal sealed record DbObjectInfo(
        int ObjectId,
        string Schema,
        string Name,
        string Type,
        string TypeDesc,
        DateTime CreateDate,
        DateTime ModifyDate,
        string? Description);

    internal sealed record ObjectResolutionCandidate(
        string Schema,
        string Name,
        string Type,
        string TypeDesc,
        int Score,
        double Similarity,
        string[] Reasons,
        string? PhysicalName,
        string ResolutionKind,
        string? Description);

    private sealed record StructureObjectResolution(
        DbObjectInfo Object,
        string RequestedSchema,
        string RequestedName,
        string? MappedName,
        bool ResolvedFromPrefix,
        bool UsedFallback);

    private sealed record DependencyEdge(
        int FromObjectId,
        string FromSchema,
        string FromName,
        string FromType,
        int ToObjectId,
        string ToSchema,
        string ToName,
        string ToType);

    private sealed record DependencyEdgeSnapshot(
        DateTimeOffset LoadedAt,
        DependencyEdge[] Edges);

    private sealed record DependencyGraphNode(
        int ObjectId,
        string Schema,
        string Name,
        string Type,
        int Depth);

    private sealed record ModuleTransactionSignal(
        string Kind,
        int LineNumber,
        string Context);

    internal sealed record ModuleDefinitionSlice(
        string Definition,
        int TotalLines,
        int? StartLine,
        int? EndLine,
        int SelectedLineCount,
        bool IsPartial,
        bool Truncated,
        string Reason,
        int ContextLines,
        int[] MatchedLines,
        ModuleDefinitionSliceSegment[] Slices)
    {
        public string[] Keywords { get; init; } = [];
        public bool KeywordsTruncated { get; init; }
        public int BeforeLines { get; init; }
        public int AfterLines { get; init; }
        public int? MaxMatches { get; init; }
        public int? TotalMatchingLines { get; init; }
        public bool MatchesTruncated { get; init; }
    }

    internal sealed record ModuleDefinitionSliceSegment(
        int StartLine,
        int EndLine,
        int LineCount);

    internal sealed record ModuleDefinitionInfo(
        string Schema,
        string Name,
        string Type,
        string TypeDesc,
        DateTime CreateDate,
        DateTime ModifyDate,
        bool? HasViewDefinition,
        bool? IsEncrypted,
        string Definition);

    private sealed record ValidationObject(
        string Schema,
        string Name,
        string Type,
        IReadOnlySet<string> Columns);

    internal sealed record ValidationTarget(
        string Schema,
        string Name,
        string Type,
        bool Exists,
        ValidationParameter[] Parameters);

    internal sealed record ValidationParameter(string Name, string DataType);

    private sealed record TsqlObjectValidation(
        string Schema,
        string Name,
        string Kind,
        string Status,
        string? Type,
        string[] Columns);

    private sealed record TsqlTypeValidation(
        string Schema,
        string Name,
        bool Exists,
        bool? IsTableType);

    private sealed record TsqlReferenceValidation(
        TsqlObjectValidation[] Objects,
        TsqlTypeValidation[] Types);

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

    internal sealed record DeploymentReadiness(
        string TargetComparisonState,
        bool TargetCompared,
        bool TargetDriftDetected,
        bool DeploymentReady,
        string RiskLevel,
        string[] ReasonCodes);

    internal sealed record ReadyToDeployContract(
        bool ReadyToDeploy,
        string Semantics,
        bool Deprecated);

    internal sealed record TargetComparisonFailure(
        string ErrorCode,
        string Message,
        string? Detail,
        string Hint,
        string? RequiredPermission);

    private sealed record ModuleCompareDatabaseInfo(
        DateTime CreateDate,
        DateTime ModifyDate,
        int DefinitionLength,
        int LineCount,
        string Sha256,
        string NormalizedSha256,
        string SqlNormalizedSha256);

    private sealed record ModuleCompareFileInfo(
        string Path,
        long LengthBytes,
        DateTime LastWriteTime,
        int TextLength,
        int LineCount,
        string Sha256,
        string NormalizedSha256,
        string SqlNormalizedSha256);

    private sealed record ModuleFileComparisonResult(
        string Schema,
        string Name,
        string Type,
        string TypeDesc,
        ModuleCompareDatabaseInfo Database,
        ModuleCompareFileInfo File,
        bool ExactMatch,
        bool NormalizedMatch,
        bool SqlNormalizedMatch,
        bool BodyMatch,
        bool SemanticMatch,
        string DifferenceKind,
        ModuleDeploymentRisk DeploymentRisk,
        string[] IgnoredWrapperDifferences,
        ModuleBodyDifference? FirstBodyDifference,
        ModuleChangedLineSummary ChangedLineSummary,
        string Summary,
        ModuleFileDiff Diff,
        string[] NextActions);

    internal sealed record ModuleChangedLineSummary(
        int Database,
        int File,
        int Returned);

    internal sealed record ModuleBodyDifference(
        int BodyLine,
        int? DatabaseLine,
        int? FileLine);

    internal sealed record ModuleSqlFileDiscovery(
        string Root,
        string[] Patterns,
        string[] ExcludePatterns,
        int ScannedFileCount,
        bool SearchTruncated,
        int CandidateCount,
        bool CandidateListTruncated,
        ModuleSqlFileCandidate[] Candidates,
        ModuleSqlFileCandidate? SelectedCandidate,
        bool Ambiguous,
        string[] SuggestedPatterns,
        string? Hint);

    internal sealed record ModuleSqlFileCandidate(
        string Path,
        string RelativePath,
        string FileName,
        long LengthBytes,
        DateTime LastWriteTime,
        int Score,
        string[] Reasons);

    internal sealed record ModuleFileDiff(
        bool Equal,
        int? FirstDifferentLine,
        int DatabaseChangedLineCount,
        int FileChangedLineCount,
        string Mode,
        bool Truncated,
        int TotalHunkCount,
        int ReturnedHunkCount,
        int OmittedHunkCount,
        ModuleFileDiffHunk[] Hunks);

    internal sealed record ModuleDeploymentRisk(
        string Level,
        bool PotentialProductionRegression,
        string[] ReasonCodes,
        string Message,
        int TotalHunkCount,
        int ReturnedHunkCount,
        int OmittedHunkCount,
        ModuleRiskIdentifierSummary AffectedIdentifiers,
        ModuleRiskIdentifierSummary TargetOnlyIdentifiers,
        ModuleRiskIdentifierSummary LocalOnlyIdentifiers);

    internal sealed record ModuleRiskIdentifierSummary(
        int TotalCount,
        int ReturnedCount,
        int OmittedCount,
        string[] Identifiers);

    private sealed record DiffOutputOptions(
        string Mode,
        int ContextLines,
        int MaxHunks,
        int MaxDiffLinesPerSide,
        bool IncludeLines);

    private sealed record DeploymentBudgetResult(
        List<Dictionary<string, object?>> Items,
        bool Truncated);

    private sealed record SqlModuleComparableLine(int OriginalLineNumber, string Text);

    internal sealed record ModuleFileDiffHunk(
        int DatabaseStartLine,
        int DatabaseEndLine,
        int FileStartLine,
        int FileEndLine,
        bool DatabaseLinesTruncated,
        bool FileLinesTruncated,
        ModuleFileDiffLine[] DatabaseLines,
        ModuleFileDiffLine[] FileLines);

    internal sealed record ModuleFileDiffLine(int LineNumber, string Text, bool Changed);

    private sealed record DiffChangeSegment(
        int DatabaseStartIndex,
        int DatabaseEndIndex,
        int FileStartIndex,
        int FileEndIndex)
    {
        public int DatabaseStartLine => DatabaseStartIndex + 1;
        public int DatabaseEndLine => DatabaseEndIndex + 1;
        public int FileStartLine => FileStartIndex + 1;
        public int FileEndLine => FileEndIndex + 1;
        public int DatabaseChangedLineCount => Math.Max(0, DatabaseEndIndex - DatabaseStartIndex + 1);
        public int FileChangedLineCount => Math.Max(0, FileEndIndex - FileStartIndex + 1);
        public int DatabaseDisplayLine => DatabaseChangedLineCount > 0 ? DatabaseStartLine : Math.Max(1, DatabaseStartLine - 1);
        public int FileDisplayLine => FileChangedLineCount > 0 ? FileStartLine : Math.Max(1, FileStartLine - 1);
    }

    internal sealed record TempTableAnalysis(TempTableInfo[] TempTables);

    internal sealed record TempTableInfo(
        string Name,
        int FirstLine,
        TempTableCreation[] Creations,
        TempTableColumn[] Columns,
        TempTableReference[] References,
        IReadOnlyDictionary<string, int> OperationCounts,
        TempTableColumnFlow[] ColumnFlow);

    internal sealed record TempTableCreation(
        int LineNumber,
        string Operation,
        string Text,
        int EndLine,
        string[] Columns);

    internal sealed record TempTableColumn(int LineNumber, string Name, string Definition);

    internal sealed record TempTableReference(
        int LineNumber,
        string Operation,
        string Text,
        int EndLine,
        string[] Columns);

    internal sealed record TempTableColumnFlow(
        string Column,
        IReadOnlyDictionary<string, int> OperationCounts,
        int[] Lines);

    private sealed record TempTableColumnFlowEvent(string Column, string Operation, int LineNumber);

    private sealed record TempTableStatement(
        int StartLine,
        int EndLine,
        string Text,
        string CompactText);

    private sealed class TempTableBuilder
    {
        public TempTableBuilder(string name)
        {
            Name = name;
        }

        public string Name { get; }

        public int FirstLine { get; private set; }

        public List<TempTableCreation> Creations { get; } = [];

        public List<TempTableColumn> Columns { get; } = [];

        public List<TempTableReference> References { get; } = [];

        public List<TempTableColumnFlowEvent> ColumnFlowEvents { get; } = [];

        public void SetFirstLine(int lineNumber)
        {
            if (FirstLine == 0 || lineNumber < FirstLine)
            {
                FirstLine = lineNumber;
            }
        }
    }

    internal sealed record UserSqlParameterSpec(
        string Name,
        object? Value,
        SqlDbType DbType,
        int? Size,
        string Definition);

    internal sealed record SqlTemplateApplication(
        string Sql,
        SqlTemplateReplacement[] Replacements);

    internal sealed record SqlTemplateReplacement(
        string Placeholder,
        bool Applied,
        int Occurrences,
        int ValueLength);

    private sealed class QueryValueTruncationInfo
    {
        public int TextValuesTruncated { get; set; }

        public HashSet<string> ColumnsWithTruncatedText { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record QueryResultColumnMetadata(
        int? ColumnOrdinal,
        string? Name,
        int? IsNullable,
        string? SystemTypeName,
        int? SystemTypeId,
        int? MaxLength,
        int? Precision,
        int? Scale,
        string? CollationName,
        int? ErrorNumber,
        int? ErrorSeverity,
        int? ErrorState,
        string? ErrorMessage);

    private sealed record MetadataBatchItemResult(
        int Index,
        string Operation,
        string Database,
        bool Ok,
        object? Result,
        object? Error);

    private sealed record TextSearchQueryColumn(string Column, string Kind, string Expression);

    private sealed record TextSearchLabelValue(string Column, string? Value);

    internal sealed record TextSearchMatchInput(string Column, string Kind, string? Value);

    internal sealed record TextSearchMatch(
        string Column,
        string Kind,
        string Term,
        int Start,
        int Length,
        string Value);

    internal sealed record ObjectMatchRow(
        int ObjectId,
        string SchemaName,
        string ObjectName,
        string ObjectType,
        string ObjectTypeDesc,
        string? Description,
        string? ParentObject,
        DateTime CreateDate,
        DateTime ModifyDate,
        string? ColumnName,
        bool MatchedObjectName,
        bool MatchedSchemaName,
        bool MatchedDescription,
        bool MatchedColumnName,
        bool MatchedColumnDescription);

    internal sealed record DescribeTablePreset(
        string Mode,
        bool IncludeIndexes,
        bool IncludeConstraints,
        bool IncludeForeignKeys,
        bool IncludeDefaults,
        bool IncludeDescriptions,
        bool IncludeTriggers = false);

    internal sealed record ColumnInfo(
        int Ordinal,
        string Name,
        string DataType,
        int? MaxLengthBytes,
        int? MaxLengthCharacters,
        byte Precision,
        byte Scale,
        bool Nullable,
        bool Identity,
        bool Computed,
        string? ComputedDefinition,
        string? DefaultConstraintName,
        string? DefaultDefinition,
        string? Description);

    private sealed record ProfileColumnMetadata(
        string DataType,
        short MaxLength,
        byte Precision,
        byte Scale,
        bool Nullable);

    internal sealed record UsageModuleSource(
        string Schema,
        string Name,
        string Type,
        string TypeDesc,
        string Definition,
        DateTime ModifyDate,
        int ObjectId = 0,
        string TypeCode = "",
        int[]? LineStartOffsets = null);

    private sealed record ModuleCatalogSnapshot(
        DateTimeOffset ValidatedAt,
        UsageModuleSource[] Modules,
        IReadOnlyDictionary<int, DateTime> Versions);

    internal sealed record UsageMatch(
        string SourceKind,
        string Schema,
        string ObjectName,
        string ObjectType,
        string ObjectTypeDesc,
        string MatchKind,
        string MatchedText,
        int? LineNumber,
        int? ColumnNumber,
        string Context,
        double Confidence,
        int? ColumnOrdinal);

    private sealed record PaginationCursor(int Offset, string Fingerprint);

    private sealed record IndexRow(
        int IndexId,
        string? IndexName,
        string TypeDesc,
        bool IsUnique,
        bool IsPrimaryKey,
        bool HasFilter,
        string? FilterDefinition,
        byte KeyOrdinal,
        int IndexColumnId,
        bool IsIncludedColumn,
        bool IsDescendingKey,
        string? ColumnName);

    private sealed record ForeignKeyRow(
        string Name,
        string ParentSchema,
        string ParentTable,
        string ParentColumn,
        string ReferencedSchema,
        string ReferencedTable,
        string ReferencedColumn,
        int Ordinal,
        string DeleteAction,
        string UpdateAction,
        bool IsDisabled,
        bool IsNotTrusted,
        string Direction);
}

internal sealed record DescribeColumnSelection(
    string[] Requested,
    string[] Matched,
    string[] Missing,
    bool AllMatched,
    int ReturnedCount,
    string? Hint,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ColumnPattern = null);

internal static class SqlDataReaderExtensions
{
    public static string GetString(this SqlDataReader reader, string name)
    {
        return reader.GetString(reader.GetOrdinal(name));
    }

    public static string? GetNullableString(this SqlDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : Convert.ToString(reader.GetValue(ordinal));
    }

    public static int GetInt32(this SqlDataReader reader, string name)
    {
        return reader.GetInt32(reader.GetOrdinal(name));
    }

    public static int? GetNullableInt32(this SqlDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : Convert.ToInt32(reader.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
    }

    public static short GetInt16(this SqlDataReader reader, string name)
    {
        return reader.GetInt16(reader.GetOrdinal(name));
    }

    public static byte GetByte(this SqlDataReader reader, string name)
    {
        return reader.GetByte(reader.GetOrdinal(name));
    }

    public static bool GetBoolean(this SqlDataReader reader, string name)
    {
        return reader.GetBoolean(reader.GetOrdinal(name));
    }

    public static bool GetBooleanFromInt(this SqlDataReader reader, string name)
    {
        return Convert.ToInt32(reader.GetValue(reader.GetOrdinal(name)), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    public static DateTime GetDateTime(this SqlDataReader reader, string name)
    {
        return reader.GetDateTime(reader.GetOrdinal(name));
    }
}

internal static class ObjectTypeMapper
{
    private static readonly Dictionary<string, string[]> PublicToSqlType = new(StringComparer.OrdinalIgnoreCase)
    {
        ["table"] = ["U"],
        ["view"] = ["V"],
        ["procedure"] = ["P", "PC"],
        ["function"] = ["FN", "IF", "TF", "FS", "FT"],
        ["trigger"] = ["TR"]
    };

    public static string[] MapObjectTypes(string[]? objectTypes)
    {
        return MapTypes(objectTypes, modulesOnly: false);
    }

    public static string[] MapModuleTypes(string[]? objectTypes)
    {
        return MapTypes(objectTypes, modulesOnly: true);
    }

    public static string[] MapAllTypes(string[]? objectTypes)
    {
        return MapTypes(objectTypes, modulesOnly: false);
    }

    public static string ToPublicType(string sqlType)
    {
        var normalized = sqlType.Trim();
        return normalized switch
        {
            "U" => "table",
            "V" => "view",
            "P" or "PC" => "procedure",
            "FN" or "IF" or "TF" or "FS" or "FT" => "function",
            "TR" => "trigger",
            _ => normalized
        };
    }

    public static string ToTypeDescription(string sqlType)
    {
        return sqlType.Trim() switch
        {
            "U" => "USER_TABLE",
            "V" => "VIEW",
            "P" => "SQL_STORED_PROCEDURE",
            "PC" => "CLR_STORED_PROCEDURE",
            "FN" => "SQL_SCALAR_FUNCTION",
            "IF" => "SQL_INLINE_TABLE_VALUED_FUNCTION",
            "TF" => "SQL_TABLE_VALUED_FUNCTION",
            "FS" => "CLR_SCALAR_FUNCTION",
            "FT" => "CLR_TABLE_VALUED_FUNCTION",
            "TR" => "SQL_TRIGGER",
            var normalized => normalized
        };
    }

    private static string[] MapTypes(string[]? objectTypes, bool modulesOnly)
    {
        bool Allowed(string type) => !modulesOnly || !type.Equals("table", StringComparison.OrdinalIgnoreCase);
        if (objectTypes is not { Length: > 0 })
            return PublicToSqlType.Where(p => Allowed(p.Key)).SelectMany(p => p.Value).ToArray();

        // An unknown filter used to look like a successful empty or partial search.
        if (objectTypes.Any(t => string.IsNullOrWhiteSpace(t) || !PublicToSqlType.ContainsKey(t) || !Allowed(t)))
            throw V4Config.Invalid("Invalid objectTypes entry. Use " +
                string.Join(", ", PublicToSqlType.Keys.Where(Allowed)) + " or omit the filter.");
        return objectTypes
            .SelectMany(type => PublicToSqlType[type])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
