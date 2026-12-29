using System.Diagnostics;
using Microsoft.Data.SqlClient;
using ModelContextProtocol.Protocol;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using static SqlServerMcp.Core.SqlErrorCatalog;

namespace SqlServerMcp.Tools;

public sealed class SqlServerToolService
{
    private readonly SqlServerMcpOptions _options;
    private readonly SqlConnectionFactory _connectionFactory;
    private readonly SqlMetadataService _metadataService;
    private readonly ILogger _logger;

    public SqlServerToolService(
        SqlServerMcpOptions options,
        SqlConnectionFactory connectionFactory,
        SqlMetadataService metadataService,
        ILogger logger)
    {
        _options = options;
        _connectionFactory = connectionFactory;
        _metadataService = metadataService;
        _logger = logger;
    }

    internal Task<CallToolResult> RunBound(string tool, Func<SqlMetadataService, Task<object>> action,
        bool write = false, string? procedure = null)
        => ExecuteAsync(tool, () => action(_metadataService), database: _options.Database,
            readOnlyOverride: !write, procedure: procedure);

    public Task<CallToolResult> ValidateTsqlScriptAsync(
        string script,
        string? sourceName,
        string? detailLevel,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteAsync(
            "validate_tsql_script",
            () => _metadataService.ValidateTsqlScriptAsync(script, sourceName, detailLevel, cancellationToken),
            database: database);
    }

    public Task<CallToolResult> ValidateTsqlFileAsync(
        string filePath,
        string? detailLevel,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteAsync(
            "validate_tsql_file",
            () => _metadataService.ValidateTsqlFileAsync(filePath, detailLevel, cancellationToken),
            database: database);
    }

    public Task<CallToolResult> ValidateDeploymentAsync(
        string filePath,
        string? detailLevel,
        string? diffMode,
        bool includeDiff,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteAsync(
            "validate_deployment",
            () => _metadataService.ValidateDeploymentAsync(
                filePath,
                detailLevel,
                diffMode,
                includeDiff,
                cancellationToken),
            database: database);
    }

    public Task<CallToolResult> CompareModulesToFilesAsync(
        DeploymentModuleInput[] modules,
        string? diffMode,
        bool onlyMismatches,
        bool? includeDiff,
        int? maxTotalTokens,
        string[]? fields,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteAsync(
            "compare_modules_to_files",
            () => _metadataService.CompareModulesToFilesAsync(
                modules,
                diffMode,
                onlyMismatches,
                includeDiff,
                maxTotalTokens,
                fields,
                cancellationToken),
            database: database);
    }

    public Task<CallToolResult> VerifyDeploymentSetAsync(
        DeploymentTableInput[]? tables,
        DeploymentModuleInput[]? modules,
        DeploymentConfigPatchInput[]? configPatches,
        bool onlyMismatches,
        bool includeDiff,
        int? maxTotalTokens,
        string[]? fields,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteAsync(
            "verify_deployment_set",
            () => _metadataService.VerifyDeploymentSetAsync(
                tables,
                modules,
                configPatches,
                onlyMismatches,
                includeDiff,
                maxTotalTokens,
                fields,
                cancellationToken),
            database: database);
    }

    public Task<CallToolResult> SearchConfigTextAsync(
        string keyword,
        string? profile,
        int? limit,
        bool includeTargets,
        bool usableOnly,
        string? cursor,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteAsync(
            "search_config_text",
            () => _metadataService.SearchConfigTextAsync(keyword, profile, limit, includeTargets, usableOnly, cursor, cancellationToken),
            database: database);
    }

    public Task<CallToolResult> VerifyConfigPatchFileAsync(
        string filePath,
        string? profile,
        bool includeValues,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteAsync(
            "verify_config_patch_file",
            () => _metadataService.VerifyConfigPatchFileAsync(filePath, profile, includeValues, cancellationToken),
            database: database);
    }

    public Task<CallToolResult> FindPageByTableAsync(
        string name,
        string? profile,
        int? limit,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteAsync(
            "find_page_by_table",
            async () =>
            {
                var (resolvedDb, _, resolvedName) = _options.ResolveOptionalQualifiedObject(database, null, name, _connectionFactory.CurrentDatabase);
                using var _ = _connectionFactory.UseDatabase(resolvedDb);
                return await _metadataService.FindPageByConfiguredReferenceAsync(
                    resolvedName,
                    "table_or_view",
                    profile,
                    limit,
                    cancellationToken);
            },
            database: TryResolveObjectDatabase(database, null, name));
    }

    public Task<CallToolResult> FindPageBySaveProcedureAsync(
        string name,
        string? profile,
        int? limit,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteAsync(
            "find_page_by_save_procedure",
            async () =>
            {
                var (resolvedDb, _, resolvedName) = _options.ResolveOptionalQualifiedObject(database, null, name, _connectionFactory.CurrentDatabase);
                using var _ = _connectionFactory.UseDatabase(resolvedDb);
                return await _metadataService.FindPageByConfiguredReferenceAsync(
                    resolvedName,
                    "save_procedure",
                    profile,
                    limit,
                    cancellationToken);
            },
            database: TryResolveObjectDatabase(database, null, name));
    }

    public Task<CallToolResult> DeployTsqlScriptAsync(
        string database,
        string? filePath,
        string? script,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        return ExecuteAsync(
            "deploy_tsql_script",
            () => _metadataService.DeployTsqlScriptAsync(database, filePath, script, dryRun, cancellationToken),
            sql: script,
            database: null,
            readOnlyOverride: dryRun ? null : false,
            effectiveDatabaseOverride: string.IsNullOrWhiteSpace(database) ? _options.Database : SqlServerMcpOptions.NormalizeIdentifier(database));
    }

    private Task<CallToolResult> ExecuteObjectAsync(
        string toolName,
        string? database,
        string schema,
        string name,
        Func<string, string, Task<object>> action)
    {
        return ExecuteAsync(
            toolName,
            async () =>
            {
                var (resolvedDb, resolvedSchema, resolvedName) = _options.ResolveQualifiedObject(
                    database,
                    schema,
                    name,
                    "dbo",
                    _connectionFactory.CurrentDatabase);
                using var _ = _connectionFactory.UseDatabase(resolvedDb);
                return await action(resolvedSchema, resolvedName);
            },
            schema,
            name,
            database: TryResolveObjectDatabase(database, schema, name));
    }

    private string? TryResolveObjectDatabase(string? explicitDatabase, string? schema, string? name)
    {
        if (!string.IsNullOrWhiteSpace(explicitDatabase))
        {
            return explicitDatabase;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        try
        {
            return _options.ResolveOptionalQualifiedObject(null, schema, name, _connectionFactory.CurrentDatabase).Database;
        }
        catch
        {
            return null;
        }
    }

    private async Task<CallToolResult> ExecuteAsync(
        string toolName,
        Func<Task<object>> action,
        string? schema = null,
        string? objectName = null,
        string? sql = null,
        string? database = null,
        bool? readOnlyOverride = null,
        string? effectiveDatabaseOverride = null,
        string? procedure = null,
        SqlMetadataService.SqlInput? sqlInput = null)
    {
        var stopwatch = Stopwatch.StartNew();
        var loggedSql = WriteOperation(toolName) is null && _options.Logging.LogSql && sql is not null
            ? SensitiveDataRedactor.Redact(sql) : null;
        if (toolName == "execute_procedure" && procedure is not null)
        {
            // Never use the raw caller string as a log field, even on a rejected RPC.
            try
            {
                var target = GuardedDataProcedure.Authorize(procedure, null, _options.Policy);
                objectName = $"{target.Schema}.{target.Name}";
            }
            catch (SqlMcpException) { /* The actual call reports validation failures. */ }
        }
        try
        {
            using var _ = string.IsNullOrWhiteSpace(database) ? null : _connectionFactory.UseDatabase(database);
            var result = await action();
            stopwatch.Stop();
            var effectiveDatabase = effectiveDatabaseOverride ?? _connectionFactory.CurrentDatabase;

            ToolLogger(toolName, stopwatch.ElapsedMilliseconds, schema, objectName, loggedSql, effectiveDatabase)
                .Information("MCP tool completed");

            return JsonResponse.SuccessResult(
                toolName,
                result,
                _options,
                _connectionFactory.CachedUserName,
                stopwatch.ElapsedMilliseconds,
                effectiveDatabase,
                readOnlyOverride);
        }
        catch (SqlMcpException ex)
        {
            stopwatch.Stop();
            var effectiveDatabase = effectiveDatabaseOverride ?? TryGetEffectiveDatabase(database);
            LogToolError(toolName, stopwatch.ElapsedMilliseconds, schema, objectName, loggedSql, ex.ErrorCode, ex.Message, effectiveDatabase);
            var suggestions = ex.Suggestions.Count > 0
                ? ex.Suggestions
                : await GetSqlErrorSuggestionsSafeAsync(ex.SqlErrorNumber, ex.Message, sqlInput?.Text ?? sql, effectiveDatabase, toolName, ex.LineNumber);
            return JsonResponse.ErrorResult(
                toolName,
                ex.ErrorCode,
                ex.Message,
                _options,
                _connectionFactory.CachedUserName,
                stopwatch.ElapsedMilliseconds,
                ex.Detail,
                ex.Hint ?? BuildSqlErrorHint(ex.ErrorCode),
                ex.SqlErrorNumber,
                ex.LineNumber,
                suggestions.Count > 0 ? suggestions : BuildSqlErrorSuggestions(ex.ErrorCode, _options.Limits.MaxCommandTimeoutSeconds),
                ex.ErrorDetails,
                effectiveDatabase,
                readOnlyOverride);
        }
        catch (SqlException ex) when (ex.Number == -2)
        {
            stopwatch.Stop();
            var effectiveDatabase = effectiveDatabaseOverride ?? TryGetEffectiveDatabase(database);
            LogToolError(toolName, stopwatch.ElapsedMilliseconds, schema, objectName, loggedSql, ErrorCodes.SqlTimeout, ex.Message, effectiveDatabase);
            return JsonResponse.ErrorResult(
                toolName,
                ErrorCodes.SqlTimeout,
                "SQL command timed out.",
                _options,
                _connectionFactory.CachedUserName,
                stopwatch.ElapsedMilliseconds,
                ex.Message,
                hint: BuildSqlErrorHint(ErrorCodes.SqlTimeout),
                suggestions: BuildSqlErrorSuggestions(ErrorCodes.SqlTimeout, _options.Limits.MaxCommandTimeoutSeconds),
                sqlErrorNumber: ex.Number,
                lineNumber: ex.LineNumber,
                database: effectiveDatabase,
                readOnlyOverride: readOnlyOverride);
        }
        catch (SqlException ex) when (ex.Number == 1222)
        {
            stopwatch.Stop();
            var effectiveDatabase = effectiveDatabaseOverride ?? TryGetEffectiveDatabase(database);
            LogToolError(toolName, stopwatch.ElapsedMilliseconds, schema, objectName, loggedSql, ErrorCodes.SqlLockTimeout, ex.Message, effectiveDatabase);
            return JsonResponse.ErrorResult(
                toolName,
                ErrorCodes.SqlLockTimeout,
                "SQL lock timeout.",
                _options,
                _connectionFactory.CachedUserName,
                stopwatch.ElapsedMilliseconds,
                ex.Message,
                sqlErrorNumber: ex.Number,
                lineNumber: ex.LineNumber,
                database: effectiveDatabase,
                readOnlyOverride: readOnlyOverride);
        }
        catch (SqlException ex) when (ex.Message.Contains("SHOWPLAN", StringComparison.OrdinalIgnoreCase))
        {
            stopwatch.Stop();
            var effectiveDatabase = effectiveDatabaseOverride ?? TryGetEffectiveDatabase(database);
            LogToolError(toolName, stopwatch.ElapsedMilliseconds, schema, objectName, loggedSql, ErrorCodes.ShowplanPermissionRequired, ex.Message, effectiveDatabase);
            return JsonResponse.ErrorResult(
                toolName,
                ErrorCodes.ShowplanPermissionRequired,
                "SQL Server denied SHOWPLAN permission.",
                _options,
                _connectionFactory.CachedUserName,
                stopwatch.ElapsedMilliseconds,
                ex.Message,
                "Grant SHOWPLAN to the MCP login, for example: GRANT SHOWPLAN TO [readonly_user];",
                ex.Number,
                ex.LineNumber,
                database: effectiveDatabase,
                readOnlyOverride: readOnlyOverride);
        }
        catch (SqlException ex)
        {
            stopwatch.Stop();
            var effectiveDatabase = effectiveDatabaseOverride ?? TryGetEffectiveDatabase(database);
            var errorCode = ClassifySqlError(ex.Number);
            LogToolError(toolName, stopwatch.ElapsedMilliseconds, schema, objectName, loggedSql, errorCode, ex.Message, effectiveDatabase);
            var suggestions = await GetSqlErrorSuggestionsSafeAsync(ex.Number, ex.Message, sqlInput?.Text ?? sql, effectiveDatabase, toolName, ex.LineNumber);
            return JsonResponse.ErrorResult(
                toolName,
                errorCode,
                ex.Message,
                _options,
                _connectionFactory.CachedUserName,
                stopwatch.ElapsedMilliseconds,
                ex.Message,
                BuildSqlErrorHint(errorCode),
                ex.Number,
                ex.LineNumber,
                suggestions.Count > 0 ? suggestions : BuildSqlErrorSuggestions(errorCode),
                database: effectiveDatabase,
                readOnlyOverride: readOnlyOverride);
        }
        catch (OperationCanceledException ex)
        {
            stopwatch.Stop();
            var effectiveDatabase = effectiveDatabaseOverride ?? TryGetEffectiveDatabase(database);
            LogToolError(toolName, stopwatch.ElapsedMilliseconds, schema, objectName, loggedSql, ErrorCodes.SqlTimeout, ex.Message, effectiveDatabase);
            return JsonResponse.ErrorResult(
                toolName,
                ErrorCodes.SqlTimeout,
                "Operation was cancelled.",
                _options,
                _connectionFactory.CachedUserName,
                stopwatch.ElapsedMilliseconds,
                ex.Message,
                hint: BuildSqlErrorHint(ErrorCodes.SqlTimeout),
                suggestions: BuildSqlErrorSuggestions(ErrorCodes.SqlTimeout, _options.Limits.MaxCommandTimeoutSeconds),
                database: effectiveDatabase,
                readOnlyOverride: readOnlyOverride);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            var effectiveDatabase = effectiveDatabaseOverride ?? TryGetEffectiveDatabase(database);
            LogToolError(toolName, stopwatch.ElapsedMilliseconds, schema, objectName, loggedSql, ErrorCodes.UnknownError, ex.Message, effectiveDatabase);
            return JsonResponse.ErrorResult(
                toolName,
                ErrorCodes.UnknownError,
                "Unexpected MCP tool error.",
                _options,
                _connectionFactory.CachedUserName,
                stopwatch.ElapsedMilliseconds,
                ex.Message,
                database: effectiveDatabase,
                readOnlyOverride: readOnlyOverride);
        }
    }

    private async Task<IReadOnlyList<string>> GetSqlErrorSuggestionsSafeAsync(
        int? sqlErrorNumber,
        string message,
        string? sql,
        string? effectiveDatabase,
        string toolName,
        int? lineNumber)
    {
        if (sqlErrorNumber is not (207 or 208) || _options.Policy?.Has(SqlPermission.ViewDefinition) == false)
        {
            return [];
        }

        try
        {
            using var _ = string.IsNullOrWhiteSpace(effectiveDatabase)
                ? null
                : _connectionFactory.UseDatabase(effectiveDatabase);
            // Both read-only commands prepend one SET line to the user script.
            var scriptLine = toolName is "run_readonly_batch" or "run_readonly_query" ? lineNumber - 1 : lineNumber;
            return await _metadataService.GetSqlErrorSuggestionsAsync(
                sqlErrorNumber.Value,
                message,
                sql,
                CancellationToken.None,
                scriptLine);
        }
        catch (Exception suggestionError)
        {
            _logger
                .ForContext("sql_error_number", sqlErrorNumber)
                .ForContext("suggestion_error", suggestionError.GetType().Name)
                .Debug("SQL error suggestion lookup failed");
            return [];
        }
    }

    private static string? WriteOperation(string tool) => tool switch
    {
        "execute_dml" => "DML",
        "execute_procedure" => "EXECUTE",
        "deploy_tsql_script" => "DDL",
        _ => null
    };

    private ILogger ToolLogger(string toolName, long elapsedMs, string? schema, string? objectName,
        string? sql, string? database)
    {
        var logger = _logger.ForContext("tool_name", toolName)
            .ForContext("elapsed_ms", elapsedMs)
            .ForContext("database", string.IsNullOrWhiteSpace(database) ? _options.Database : database);
        if (WriteOperation(toolName) is { } operation)
        {
            logger = logger.ForContext("operation", operation);
            return objectName is null ? logger : logger.ForContext("procedure", objectName);
        }
        return logger.ForContext("schema", schema).ForContext("object", objectName).ForContext("sql", sql);
    }

    private void LogToolError(string toolName, long elapsedMs, string? schema, string? objectName,
        string? sql, string errorCode, string errorMessage, string? database = null)
    {
        var logger = ToolLogger(toolName, elapsedMs, schema, objectName, sql, database)
            .ForContext("error_code", errorCode);
        // Driver errors can echo values from the failed write.
        if (WriteOperation(toolName) is null)
            logger = logger.ForContext("error_message", SensitiveDataRedactor.Redact(errorMessage));
        logger.Warning("MCP tool failed");
    }

    private string TryGetEffectiveDatabase(string? requestedDatabase)
    {
        try
        {
            return _options.ResolveAllowedDatabase(requestedDatabase, _connectionFactory.CurrentDatabase);
        }
        catch
        {
            return _options.Database;
        }
    }
}
