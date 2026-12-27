using System.Diagnostics;
using Microsoft.Data.SqlClient;
using ModelContextProtocol.Protocol;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tools;

public sealed class SqlServerToolService
{
    private readonly SqlServerMcpOptions _options;
    private readonly SqlConnectionFactory _connectionFactory;
    private readonly SqlMetadataService _metadataService;
    private readonly ILogger _logger;
    internal SqlMetadataService? ComparisonSource { get; init; }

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

    public Task<CallToolResult> TestConnectionAsync(CancellationToken cancellationToken, string? database = null)
    {
        return ExecuteAsync("test_connection", () => _metadataService.TestConnectionAsync(cancellationToken), database: database);
    }

    public Task<CallToolResult> HealthCheckAsync(CancellationToken cancellationToken, string? database = null)
    {
        return ExecuteAsync("health_check", () => _metadataService.HealthCheckAsync(cancellationToken), database: database);
    }

    public Task<CallToolResult> CompareModulesAsync(string schema, string name, string otherSchema, string otherName,
        bool ignoreDeclaredName, string? diffMode, int? maxHunks, int? maxDiffLinesPerSide, CancellationToken cancellationToken,
        string? database = null, string? otherDatabase = null)
        => ExecuteAsync("compare_modules", () =>
        {
            var (leftDb, _, _) = _options.ResolveQualifiedObject(database, schema, name, "dbo", _connectionFactory.CurrentDatabase);
            using var _ = _connectionFactory.UseDatabase(leftDb);
            return _metadataService.CompareModulesAsync(schema, name, otherSchema, otherName,
                ignoreDeclaredName, diffMode, maxHunks, maxDiffLinesPerSide, cancellationToken, leftDb, otherDatabase, ComparisonSource);
        }, schema, name, database: TryResolveObjectDatabase(database, schema, name));

    public Task<CallToolResult> GetQueryStoreSummaryAsync(string schema, string? name, string? since, string? until,
        int? limit, string? sortBy, CancellationToken cancellationToken, string? database = null,
        bool includeAdhoc = true, string? executionType = null, int? snippetLength = null, bool includeWaitStats = false)
        => ExecuteQueryStoreAsync("get_query_store_summary", database, schema, name,
            (s, n) => _metadataService.GetQueryStoreSummaryAsync(s, n, since, until, limit, sortBy, cancellationToken,
                includeAdhoc, executionType, snippetLength, includeWaitStats));

    public Task<CallToolResult> GetQueryStorePlanAsync(string schema, string? name, string planId, bool includeXml,
        CancellationToken cancellationToken, string? database = null)
        => ExecuteQueryStoreAsync("get_query_store_plan", database, schema, name,
            (s, n) => _metadataService.GetQueryStorePlanAsync(s, n, planId, includeXml, cancellationToken));

    private Task<CallToolResult> ExecuteQueryStoreAsync(string tool, string? database, string schema, string? name,
        Func<string, string?, Task<object>> action)
        => string.IsNullOrWhiteSpace(name)
            ? ExecuteAsync(tool, () => action(schema, null), database: database)
            : ExecuteObjectAsync(tool, database, schema, name, (s, n) => string.IsNullOrWhiteSpace(n)
                ? throw new SqlMcpException(ErrorCodes.ConfigInvalid, "A qualified Query Store object name cannot be empty.")
                : action(s, n));

    public Task<CallToolResult> FindObjectsAsync(
        string? keyword = null,
        string[]? objectTypes = null,
        int? limit = null,
        string? cursor = null,
        CancellationToken cancellationToken = default,
        string? database = null,
        string? modifiedSince = null,
        string? sortBy = null)
    {
        return ExecuteAsync(
            "find_objects",
            () => _metadataService.FindObjectsAsync(keyword, objectTypes, limit, cursor, cancellationToken, modifiedSince, sortBy),
            database: database);
    }

    public Task<CallToolResult> ResolveObjectAsync(
        string name,
        string? schema,
        string[]? objectTypes,
        int? limit,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteAsync(
            "resolve_object",
            () => _metadataService.ResolveObjectAsync(name, schema, objectTypes, limit, cancellationToken),
            schema,
            name,
            database: TryResolveObjectDatabase(database, schema, name));
    }

    public Task<CallToolResult> DescribeTableAsync(
        string schema,
        string name,
        string? mode,
        string[]? columns,
        bool? includeIndexes,
        bool? includeConstraints,
        bool? includeForeignKeys,
        bool? includeDefaults,
        bool? includeDescriptions,
        CancellationToken cancellationToken,
        string? database = null,
        string? columnPattern = null,
        bool? includeTriggers = null)
    {
        return ExecuteObjectAsync(
            "describe_table",
            database,
            schema,
            name,
            (s, n) => _metadataService.DescribeTableAsync(
                s,
                n,
                mode,
                columns,
                includeIndexes,
                includeConstraints,
                includeForeignKeys,
                includeDefaults,
                includeDescriptions,
                cancellationToken,
                columnPattern,
                includeTriggers));
    }

    public Task<CallToolResult> GetObjectOverviewAsync(
        string schema,
        string name,
        bool includeColumns,
        bool includeIndexes,
        bool includeDependencies,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteObjectAsync(
            "get_object_overview",
            database,
            schema,
            name,
            (s, n) => _metadataService.GetObjectOverviewAsync(s, n, includeColumns, includeIndexes, includeDependencies, cancellationToken));
    }

    public Task<CallToolResult> FindColumnAsync(
        string column,
        bool exact,
        int? limit,
        string? cursor,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteAsync("find_column", () => _metadataService.FindColumnAsync(column, exact, limit, cursor, cancellationToken), database: database);
    }

    public Task<CallToolResult> ProfileColumnAsync(
        string schema,
        string name,
        string column,
        string? expectedFormat,
        int sampleLimit,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteObjectAsync(
            "profile_column",
            database,
            schema,
            name,
            (s, n) => _metadataService.ProfileColumnAsync(
                s,
                n,
                column,
                expectedFormat,
                sampleLimit,
                cancellationToken));
    }

    public Task<CallToolResult> GetIndexesAsync(string schema, string name, CancellationToken cancellationToken, string? database = null)
    {
        return ExecuteObjectAsync("get_indexes", database, schema, name, (s, n) => _metadataService.GetIndexesAsync(s, n, cancellationToken));
    }

    public Task<CallToolResult> GetConstraintsAsync(string schema, string name, CancellationToken cancellationToken, string? database = null)
    {
        return ExecuteObjectAsync("get_constraints", database, schema, name, (s, n) => _metadataService.GetConstraintsAsync(s, n, cancellationToken));
    }

    public Task<CallToolResult> GetForeignKeysAsync(string schema, string name, CancellationToken cancellationToken, string? database = null)
    {
        return ExecuteObjectAsync("get_foreign_keys", database, schema, name, (s, n) => _metadataService.GetForeignKeysAsync(s, n, cancellationToken));
    }

    public Task<CallToolResult> SearchSqlModulesAsync(
        string keyword,
        string[]? objectTypes,
        int? limit,
        string? cursor,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteAsync("search_sql_modules", () => _metadataService.SearchSqlModulesAsync(keyword, objectTypes, limit, cursor, cancellationToken), database: database);
    }

    public Task<CallToolResult> GetModuleDefinitionAsync(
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
        string? database = null,
        bool outline = false)
    {
        return ExecuteObjectAsync(
            "get_module_definition",
            database,
            schema,
            name,
            (s, n) => _metadataService.GetModuleDefinitionAsync(
                s,
                n,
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
                includeLineNumbers,
                cancellationToken,
                outline));
    }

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

    public Task<CallToolResult> CompareTableToFileAsync(
        string schema,
        string name,
        string filePath,
        bool includeDetails,
        bool includeDescriptions,
        int? maxTotalTokens,
        string[]? fields,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteObjectAsync(
            "compare_table_to_file",
            database,
            schema,
            name,
            (s, n) => _metadataService.CompareTableToFileAsync(
                s,
                n,
                filePath,
                includeDetails,
                includeDescriptions,
                maxTotalTokens,
                fields,
                cancellationToken));
    }

    public Task<CallToolResult> CompareModuleToFileAsync(
        string schema,
        string name,
        string filePath,
        int? contextLines,
        string? diffMode,
        int? maxHunks,
        int? maxDiffLinesPerSide,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteObjectAsync(
            "compare_module_to_file",
            database,
            schema,
            name,
            (s, n) => _metadataService.CompareModuleToFileAsync(
                s,
                n,
                filePath,
                contextLines,
                diffMode,
                maxHunks,
                maxDiffLinesPerSide,
                cancellationToken));
    }

    public Task<CallToolResult> CompareModuleToRepoAsync(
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
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteObjectAsync(
            "compare_module_to_repo",
            database,
            schema,
            name,
            (s, n) => _metadataService.CompareModuleToRepoAsync(
                s,
                n,
                root,
                patterns,
                excludePatterns,
                maxCandidates,
                contextLines,
                diffMode,
                maxHunks,
                maxDiffLinesPerSide,
                cancellationToken));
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

    public Task<CallToolResult> AnalyzeModuleTempTablesAsync(
        string schema,
        string name,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteObjectAsync(
            "analyze_module_temp_tables",
            database,
            schema,
            name,
            (s, n) => _metadataService.AnalyzeModuleTempTablesAsync(s, n, cancellationToken));
    }

    public Task<CallToolResult> GetDependenciesAsync(
        string schema,
        string name,
        string? direction,
        CancellationToken cancellationToken,
        string? database = null, bool includeTextMatches = true)
    {
        return ExecuteObjectAsync(
            "get_dependencies",
            database,
            schema,
            name,
            (s, n) => _metadataService.GetDependenciesAsync(s, n, direction, cancellationToken, includeTextMatches));
    }

    public Task<CallToolResult> GetCallersAsync(
        string schema,
        string name,
        string[]? objectTypes,
        int? limit,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteObjectAsync(
            "get_callers",
            database,
            schema,
            name,
            (s, n) => _metadataService.GetCallersAsync(s, n, objectTypes, limit, cancellationToken));
    }

    public Task<CallToolResult> GetCalleesAsync(
        string schema,
        string name,
        int? limit,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteObjectAsync(
            "get_callees",
            database,
            schema,
            name,
            (s, n) => _metadataService.GetCalleesAsync(s, n, limit, cancellationToken));
    }

    public Task<CallToolResult> GetDependencyGraphAsync(
        string schema,
        string name,
        string direction,
        int maxDepth,
        int? limit,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteObjectAsync(
            "get_dependency_graph",
            database,
            schema,
            name,
            (s, n) => _metadataService.GetDependencyGraphAsync(
                s,
                n,
                direction,
                maxDepth,
                limit,
                cancellationToken));
    }

    public Task<CallToolResult> FindUsageAsync(
        string name,
        string? schema,
        string[]? objectTypes,
        string? matchMode,
        int? limit,
        string? cursor,
        CancellationToken cancellationToken,
        string? database = null)
    {
        var normalizedMode = matchMode?.Trim();
        var isNonIdentifierPattern = normalizedMode is not null
            && (normalizedMode.Equals("exact_text", StringComparison.OrdinalIgnoreCase)
                || normalizedMode.Equals("contains", StringComparison.OrdinalIgnoreCase)
                || normalizedMode.Equals("regex", StringComparison.OrdinalIgnoreCase));

        return ExecuteAsync(
            "find_usage",
            async () =>
            {
                if (isNonIdentifierPattern)
                {
                    var targetDb = _options.ResolveAllowedDatabase(database, _connectionFactory.CurrentDatabase);
                    using var literalDbScope = _connectionFactory.UseDatabase(targetDb);
                    return await _metadataService.FindUsageAsync(name, schema, objectTypes, matchMode, limit, cursor, cancellationToken);
                }

                var (resolvedDb, resolvedSchema, resolvedName) = _options.ResolveOptionalQualifiedObject(database, schema, name, _connectionFactory.CurrentDatabase);
                using var objectDbScope = _connectionFactory.UseDatabase(resolvedDb);
                return await _metadataService.FindUsageAsync(resolvedName, resolvedSchema, objectTypes, matchMode, limit, cursor, cancellationToken);
            },
            schema,
            name,
            database: isNonIdentifierPattern ? database : TryResolveObjectDatabase(database, schema, name));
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

    public Task<CallToolResult> FindFieldConsumersAsync(
        string column,
        string? schema,
        string? profile,
        int? limit,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteAsync(
            "find_field_consumers",
            () => _metadataService.FindFieldConsumersAsync(column, schema, profile, limit, cancellationToken),
            schema,
            column,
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

    public Task<CallToolResult> RunReadonlyQueryAsync(
        string? sql = null,
        IReadOnlyDictionary<string, object?>? parameters = null,
        int? maxRows = null,
        string? cursor = null,
        CancellationToken cancellationToken = default,
        string? database = null,
        string? sqlFile = null,
        int? timeoutSeconds = null,
        bool includeColumnTypes = false,
        string? rowFormat = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
    {
        var input = new SqlMetadataService.SqlInput(sql, sqlFile);
        return ExecuteAsync(
            "run_readonly_query",
            () => _metadataService.RunReadonlyQueryCoreAsync(input, parameters, maxRows, cursor, cancellationToken, timeoutSeconds, includeColumnTypes, rowFormat, templateValues, sessionContext),
            sql: sql,
            database: database,
            sqlInput: input);
    }

    public Task<CallToolResult> RunReadonlyBatchAsync(
        string? sql = null,
        IReadOnlyDictionary<string, object?>? parameters = null,
        int? maxRows = null,
        CancellationToken cancellationToken = default,
        string? database = null,
        string? sqlFile = null,
        int? timeoutSeconds = null,
        bool includeColumnTypes = false,
        string? rowFormat = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
    {
        var input = new SqlMetadataService.SqlInput(sql, sqlFile);
        return ExecuteAsync(
            "run_readonly_batch",
            () => _metadataService.RunReadonlyBatchCoreAsync(input, parameters, maxRows, cancellationToken, timeoutSeconds, includeColumnTypes, rowFormat, templateValues, sessionContext),
            sql: sql,
            database: database,
            sqlInput: input);
    }

    public Task<CallToolResult> ReadLobAsync(
        string sql,
        IReadOnlyDictionary<string, object?>? parameters,
        int? chunkSize,
        string? cursor,
        long? offset,
        bool inspectBase64GzipXml,
        string? targetElementName,
        string? targetAttributeName,
        string? targetAttributeValue,
        string[]? searchTerms,
        int? searchContextCharacters,
        int? maxMatchesPerTerm,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteAsync(
            "read_lob",
            () => _metadataService.ReadLobAsync(
                sql,
                parameters,
                chunkSize,
                cursor,
                inspectBase64GzipXml,
                targetElementName,
                targetAttributeName,
                targetAttributeValue,
                searchTerms,
                searchContextCharacters,
                maxMatchesPerTerm,
                cancellationToken,
                offset),
            sql: sql,
            database: database);
    }

    public Task<CallToolResult> InspectReportPayloadAsync(
        string reportStringBase64,
        string? targetElementName,
        string? targetAttributeName,
        string? targetAttributeValue)
    {
        return ExecuteAsync(
            "inspect_report_payload",
            () => Task.FromResult(
                _metadataService.InspectReportPayload(
                    reportStringBase64,
                    targetElementName,
                    targetAttributeName,
                    targetAttributeValue)));
    }

    public Task<CallToolResult> CompareReportPayloadsAsync(
        string originalReportStringBase64,
        string candidateReportStringBase64,
        string? targetElementName,
        string? targetAttributeName,
        string? targetAttributeValue,
        string? originalFragmentBase64,
        string? replacementFragmentBase64)
    {
        return ExecuteAsync(
            "compare_report_payloads",
            () => Task.FromResult(
                _metadataService.CompareReportPayloads(
                    originalReportStringBase64,
                    candidateReportStringBase64,
                    targetElementName,
                    targetAttributeName,
                    targetAttributeValue,
                    originalFragmentBase64,
                replacementFragmentBase64)));
    }

    public Task<CallToolResult> ReplaceReportPayloadFragmentAsync(
        string originalReportStringBase64,
        string originalFragmentBase64,
        string replacementFragmentBase64,
        string? targetElementName,
        string? targetAttributeName,
        string? targetAttributeValue,
        GuardedReportPatchTarget? patchTarget)
    {
        return ExecuteAsync(
            "replace_report_payload_fragment",
            () => Task.FromResult(
                _metadataService.ReplaceReportPayloadFragment(
                    originalReportStringBase64,
                    originalFragmentBase64,
                    replacementFragmentBase64,
                    targetElementName,
                    targetAttributeName,
                    targetAttributeValue,
                    patchTarget)));
    }

    public Task<CallToolResult> GenerateGuardedReportPatchAsync(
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
        return ExecuteAsync(
            "generate_guarded_report_patch",
            () => Task.FromResult(
                _metadataService.GenerateGuardedReportPatch(
                    schema,
                    table,
                    keyColumn,
                    keyValue,
                    keySqlType,
                    reportColumn,
                    reportColumnSqlType,
                    originalReportStringBase64,
                    candidateReportStringBase64,
                    originalFragmentBase64,
                    replacementFragmentBase64,
                    targetElementName,
                    targetAttributeName,
                    targetAttributeValue)));
    }

    public Task<CallToolResult> DescribeQueryResultAsync(
        string? sql = null,
        IReadOnlyDictionary<string, object?>? parameters = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        CancellationToken cancellationToken = default,
        string? database = null,
        string? sqlFile = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
    {
        var input = new SqlMetadataService.SqlInput(sql, sqlFile);
        return ExecuteAsync(
            "describe_query_result",
            () => _metadataService.DescribeQueryResultCoreAsync(input, parameters, templateValues, cancellationToken, sessionContext),
            sql: sql,
            database: database,
            sqlInput: input);
    }

    public Task<CallToolResult> ExplainQueryPlanAsync(
        string? sql = null,
        bool includeXml = false,
        CancellationToken cancellationToken = default,
        string? database = null,
        string? sqlFile = null,
        int? timeoutSeconds = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
    {
        var input = new SqlMetadataService.SqlInput(sql, sqlFile);
        return ExecuteAsync(
            "explain_query_plan",
            () => _metadataService.ExplainQueryPlanCoreAsync(input, includeXml, cancellationToken, timeoutSeconds, templateValues, sessionContext),
            sql: sql,
            database: database,
            sqlInput: input);
    }

    public Task<CallToolResult> ExplainQueryPlanSummaryAsync(
        string? sql = null,
        CancellationToken cancellationToken = default,
        string? database = null,
        string? sqlFile = null,
        int? timeoutSeconds = null,
        IReadOnlyDictionary<string, object?>? templateValues = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
    {
        var input = new SqlMetadataService.SqlInput(sql, sqlFile);
        return ExecuteAsync(
            "explain_query_plan_summary",
            () => _metadataService.ExplainQueryPlanCoreAsync(input, false, cancellationToken, timeoutSeconds, templateValues, sessionContext),
            sql: sql,
            database: database,
            sqlInput: input);
    }

    public Task<CallToolResult> BatchMetadataAsync(
        MetadataBatchRequest[] requests,
        CancellationToken cancellationToken,
        string? database = null)
    {
        return ExecuteAsync(
            "batch_metadata",
            () => _metadataService.BatchMetadataAsync(requests, cancellationToken),
            database: database);
    }

    public Task<CallToolResult> ReloadConnectionAsync(CancellationToken cancellationToken, string? database = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var selected = _options.ResolveAllowedDatabase(database);
        _connectionFactory.Reload();
        _metadataService.ClearMetadataCaches();
        return Task.FromResult(JsonResponse.SuccessResult(
            "reload_connection",
            new
            {
                reloaded = true,
                message = "Credential cache, SQL connection pools, and metadata caches were cleared."
            },
            _options,
            _connectionFactory.CachedUserName,
            0, selected));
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

    internal static string ClassifySqlError(int number)
    {
        return number switch
        {
            207 => ErrorCodes.SqlInvalidColumn,
            208 => ErrorCodes.SqlInvalidObject,
            8180 => ErrorCodes.SqlRemotePrepareFailed,
            209 => ErrorCodes.SqlAmbiguousColumn,
            130 or 144 or 8124 => ErrorCodes.SqlAggregateUsageError,
            8120 => ErrorCodes.SqlUngroupedSelectColumn,
            8127 => ErrorCodes.SqlUngroupedOrderByColumn,
            8711 => ErrorCodes.SqlOrderedAggregateConflict,
            9829 => ErrorCodes.SqlStringAggOverflow,
            1205 => ErrorCodes.SqlDeadlockVictim,
            2715 => ErrorCodes.SqlInvalidType,
            229 or 262 or 297 or 300 or 8189 => ErrorCodes.SqlServerPermissionRequired,
            201 or 8144 => ErrorCodes.SqlParameterMismatch,
            102 or 156 => ErrorCodes.SqlSyntaxError,
            13609 => ErrorCodes.SqlInvalidJson,
            206 or 241 or 242 or 245 or 529 or 8114 or 8115 => ErrorCodes.SqlTypeConversionError,
            451 or 468 or 4191 => ErrorCodes.SqlCollationConflict,
            >= 7300 and <= 7399 => ErrorCodes.SqlLinkedServerError,
            557 => ErrorCodes.SqlFunctionExecutionRestricted,
            _ => ErrorCodes.UnknownError
        };
    }

    internal static string? BuildSqlErrorHint(string errorCode)
    {
        return errorCode switch
        {
            ErrorCodes.SqlTimeout => "Narrow time or ID filters first. For read-only queries, batches and estimated plans, timeoutSeconds can be increased up to limits.maxCommandTimeoutSeconds.",
            ErrorCodes.SqlConnectionFailed => SqlConnectionFactory.ConnectionFailedHint,
            ErrorCodes.SqlInvalidObject => "Use find_objects with resolve to find the intended table, view, procedure, or function.",
            ErrorCodes.SqlInvalidColumn => "Use describe_table or find_objects with column to inspect available columns.",
            ErrorCodes.SqlRemotePrepareFailed => "SQL Server could not prepare a remote OPENQUERY or parameterized statement (sp_prepare). Inspect the embedded invalid column or object message and verify the remote schema and columns inside OPENQUERY. Use describe_table for local objects.",
            ErrorCodes.SqlAmbiguousColumn => "Qualify the ambiguous column with its table alias, for example A.create_time.",
            ErrorCodes.SqlAggregateUsageError => "SQL Server disallows nested aggregates or subqueries inside an aggregate or GROUP BY, and mixing outer and local columns inside a correlated aggregate. Pre-compute the expression in a CTE, derived table, CROSS APPLY or OUTER APPLY.",
            ErrorCodes.SqlUngroupedSelectColumn => "SELECT references an ungrouped column. Remove it or aggregate it at the intended grain. Extra GROUP BY keys can split groups.",
            ErrorCodes.SqlUngroupedOrderByColumn => "ORDER BY references an ungrouped column. Sort by a grouping key or an aggregate alias. Extra GROUP BY keys can split groups.",
            ErrorCodes.SqlOrderedAggregateConflict => "STRING_AGG calls with WITHIN GROUP in the same query scope have incompatible ORDER BY clauses. Align the sort expressions and directions or split the aggregates into separate CTEs or subqueries.",
            ErrorCodes.SqlStringAggOverflow => "STRING_AGG exceeded 8,000 bytes. Cast the input expression to NVARCHAR(MAX) inside STRING_AGG using CAST(... AS NVARCHAR(MAX)) or CONVERT(NVARCHAR(MAX), ...).",
            ErrorCodes.SqlDeadlockVictim => "SQL Server chose this query as a deadlock victim. Retry the read-only query. Consider WITH (NOLOCK) only if dirty reads are acceptable for diagnostics.",
            ErrorCodes.SqlInvalidType => "Use validate_tsql with script to verify referenced user-defined types.",
            ErrorCodes.SqlParameterMismatch => "Inspect the target procedure parameters or validate the T-SQL script.",
            ErrorCodes.SqlSyntaxError => "Use validate_tsql with script for line-and-column syntax diagnostics.",
            ErrorCodes.SqlInvalidJson => "Inspect the source with ISJSON or read_lob. For JSON_VALUE/OPENJSON, pass CASE WHEN ISJSON(payload)=1 THEN payload ELSE NULL END and report invalid rows separately; a WHERE predicate alone does not guarantee evaluation order.",
            ErrorCodes.SqlTypeConversionError => "Inspect actual column data types with describe_table or describe_query_result before casting or joining (for example uniqueidentifier vs bigint/nvarchar). Use TRY_CONVERT/TRY_CAST when dirty text rows may exist.",
            ErrorCodes.SqlCollationConflict => "Use a common collation (e.g. COLLATE DATABASE_DEFAULT) for comparisons, joins or STRING_AGG inputs. For UNION ALL, apply it to the text column at the same position in each branch.",
            ErrorCodes.SqlLinkedServerError => "SQL Server's OLE DB / linked-server provider rejected the remote query or metadata request. Verify the remote catalog/schema inside OPENQUERY and check linked-server connectivity.",
            ErrorCodes.SqlFunctionExecutionRestricted => "SQL Server rejected an operation inside a referenced function. Inspect the function and its dependencies with get_module_definition and get_dependencies using direction=callees (replaces get_callees). Repeating SHOWPLAN or relaxing the MCP read-only guard will not repair the function.",
            ErrorCodes.SqlServerPermissionRequired => "SQL Server denied the submitted query. Call health_check to inspect effective SQL permissions separately from MCP policy, including server state or trace permissions for sys.traces.",
            _ => null
        };
    }

    internal static string[] BuildSqlErrorSuggestions(string errorCode, int? maxCommandTimeoutSeconds = null)
    {
        return errorCode switch
        {
            ErrorCodes.SqlTimeout => [
                "Filter by time or ID before applying CROSS APPLY sys.dm_exec_sql_text.",
                "Use get_query_store_summary for historical workload diagnostics.",
                $"For tools supporting timeoutSeconds, request up to {maxCommandTimeoutSeconds?.ToString() ?? "limits.maxCommandTimeoutSeconds"} seconds."
            ],
            ErrorCodes.SqlConnectionFailed => ["Stop retrying SQL tools on SQL_CONNECTION_FAILED and immediately remind the user to check intranet/VPN connectivity."],
            ErrorCodes.SqlInvalidObject => ["Call find_objects with resolve set to the reported object name."],
            ErrorCodes.SqlInvalidColumn => ["Call describe_table for the source object.", "Call find_objects with column set to the reported column name."],
            ErrorCodes.SqlRemotePrepareFailed => ["Check the underlying provider error and column names inside OPENQUERY.", "For local objects, compare sp_prepare parameters and columns with describe_table."],
            ErrorCodes.SqlAmbiguousColumn => ["Use the intended table alias (for example A.create_time) in SELECT, JOIN, WHERE and ORDER BY."],
            ErrorCodes.SqlAggregateUsageError => ["Move the inner calculation into a CTE or CROSS APPLY and aggregate its result column in the outer query."],
            ErrorCodes.SqlUngroupedSelectColumn => ["For the latest date per group, select MAX(event_date) instead of event_date."],
            ErrorCodes.SqlUngroupedOrderByColumn => ["For totals, select SUM(amount) AS total and use ORDER BY total DESC."],
            ErrorCodes.SqlOrderedAggregateConflict => ["Use identical WITHIN GROUP (ORDER BY ...) clauses or join separately aggregated CTEs."],
            ErrorCodes.SqlStringAggOverflow => ["Use STRING_AGG(CAST(value AS NVARCHAR(MAX)), N',') so the input is widened before aggregation."],
            ErrorCodes.SqlDeadlockVictim => ["Retry the read-only query after a short delay. If deadlocks recur, narrow the read or inspect blocking."],
            ErrorCodes.SqlInvalidType => ["Call validate_tsql with script and inspect unresolved types."],
            ErrorCodes.SqlParameterMismatch => ["Compare supplied arguments with the module parameter definition."],
            ErrorCodes.SqlSyntaxError => ["Call validate_tsql with script to get parser diagnostics."],
            ErrorCodes.SqlTypeConversionError => ["Call describe_table on the joined/filtered tables to verify column data types.", "Use TRY_CONVERT instead of implicit conversion when scanning text columns."],
            ErrorCodes.SqlCollationConflict => [
                "Add COLLATE DATABASE_DEFAULT to the conflicting string expression.",
                "For UNION ALL, use the same collation in each branch, for example label COLLATE DATABASE_DEFAULT AS label."
            ],
            ErrorCodes.SqlLinkedServerError => ["Inspect the remote schema/object inside OPENQUERY."],
            ErrorCodes.SqlServerPermissionRequired => ["Call health_check and inspect permissions.sqlServerEffectivePermissions, permissions.mcpPolicy, and permissions.serverLevelDmvAccess.blockedBy."],
            _ => []
        };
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
