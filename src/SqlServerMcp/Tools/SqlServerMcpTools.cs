using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SqlServerMcp.Tools;

[McpServerToolType]
public static class SqlServerMcpTools
{
    [McpServerTool(ReadOnly = true), Description("Discover tables, views, procedures, functions, and triggers by modification date, object name, schema, columns, or MS_Description. Use before overview/definition tools when the exact object is unknown.")]
    public static Task<CallToolResult> FindObjects(
        SqlServerToolService service,
        [Description("Keyword text. Space-separated terms are matched independently.")] string? keyword = null,
        [Description("Object types to include: table, view, procedure, function, trigger.")] string[]? objectTypes = null,
        [Description("Maximum objects to return.")] int? limit = null,
        [Description("Opaque pagination cursor returned by a previous find_objects call.")] string? cursor = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default,
        [Description("Inclusive ISO 8601 date or timestamp. Supply keyword or modifiedSince. Unzoned values use server time.")] string? modifiedSince = null,
        [Description("relevance (default with keyword), modify_date (newest first, default without keyword), or name.")] string? sortBy = null)
    {
        return service.FindObjectsAsync(keyword, objectTypes, limit, cursor, cancellationToken, database, modifiedSince, sortBy);
    }

    [McpServerTool(ReadOnly = true), Description("Resolve an object name, report whether it exists, and rank similar tables, views, procedures, and functions including vwp_/vwt_/vwpr_/vwtr_ physical-name mappings.")]
    public static Task<CallToolResult> ResolveObject(
        SqlServerToolService service,
        [Description("Object name, optionally schema-qualified such as dbo.puRequest.")] string name,
        [Description("Optional schema when name is not schema-qualified.")] string? schema = null,
        [Description("Object types to include: table, view, procedure, function, trigger.")] string[]? objectTypes = null,
        [Description("Maximum candidates to return.")] int? limit = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.ResolveObjectAsync(name, schema, objectTypes, limit, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Check columns, indexes and foreign keys without a storage or dependency lookup. Combine tables in batch_metadata. Use mode=compact for a short column list. Check columnSelection.missing for requested columns that were not found.")]
    public static Task<CallToolResult> DescribeTable(
        SqlServerToolService service,
        [Description("Table or view name (optionally schema-qualified, e.g. dbo.TableName).")] string name,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Preset: compact (alias summary, one string per column), shape (default), write_contract, keys, performance, or full.")] string? mode = null,
        [Description("Optional column names to return. Existing names are returned even when other requested names are missing; see columnSelection in the response.")] string[]? columns = null,
        [Description("Override whether index metadata is included.")] bool? includeIndexes = null,
        [Description("Override whether primary key, unique, default, and check constraints are included.")] bool? includeConstraints = null,
        [Description("Override whether outgoing and incoming foreign keys are included.")] bool? includeForeignKeys = null,
        [Description("Override whether per-column default metadata is included.")] bool? includeDefaults = null,
        [Description("Override whether object and column descriptions are included.")] bool? includeDescriptions = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default,
        [Description("Case-insensitive substring, or whole-name wildcard pattern with * or %. Intersects columns.")] string? columnPattern = null,
        [Description("Include trigger metadata and events. Defaults to true only in full mode.")] bool? includeTriggers = null)
    {
        return service.DescribeTableAsync(
            schema,
            name,
            mode,
            columns,
            includeIndexes,
            includeConstraints,
            includeForeignKeys,
            includeDefaults,
            includeDescriptions,
            cancellationToken,
            database,
            columnPattern,
            includeTriggers);
    }

    [McpServerTool(ReadOnly = true), Description("Overview of a known SQL object: structure, dates, storage, triggers and dependencies. Use batch_metadata for multiple catalog-only overviews. Check incomplete and unavailableSections. For exact counts use run_readonly_query.")]
    public static Task<CallToolResult> GetObjectOverview(
        SqlServerToolService service,
        [Description("Object name (optionally schema-qualified, e.g. dbo.ObjName).")] string name,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Include table/view column metadata.")] bool includeColumns = true,
        [Description("Include table/view index metadata.")] bool includeIndexes = true,
        [Description("Include incoming/outgoing dependency metadata.")] bool includeDependencies = true,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.GetObjectOverviewAsync(schema, name, includeColumns, includeIndexes, includeDependencies, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Find tables and views that contain a column name.")]
    public static Task<CallToolResult> FindColumn(
        SqlServerToolService service,
        [Description("Column name or search text.")] string column,
        [Description("When true, match the exact column name; otherwise use LIKE.")] bool exact = true,
        [Description("Maximum rows to return.")] int? limit = null,
        [Description("Opaque pagination cursor returned by a previous find_objects column search.")] string? cursor = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.FindColumnAsync(column, exact, limit, cursor, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Profile one column with NULL/empty counts, length statistics and distribution, values at the declared limit, optional format checks, and bounded samples.")]
    public static Task<CallToolResult> ProfileColumn(
        SqlServerToolService service,
        [Description("Table or view name (optionally schema-qualified, e.g. dbo.TableName).")] string name,
        [Description("Column name.")] string column,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Optional format check: json, numeric, or csv.")] string? expectedFormat = null,
        [Description("Maximum sample values to return, from 0 to 20.")] int sampleLimit = 5,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.ProfileColumnAsync(schema, name, column, expectedFormat, sampleLimit, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Return index metadata for a table or view.")]
    public static Task<CallToolResult> GetIndexes(
        SqlServerToolService service,
        [Description("Table or view name (optionally schema-qualified, e.g. dbo.TableName).")] string name,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.GetIndexesAsync(schema, name, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Return primary key, unique, default, and check constraints for a table or view.")]
    public static Task<CallToolResult> GetConstraints(
        SqlServerToolService service,
        [Description("Table or view name (optionally schema-qualified, e.g. dbo.TableName).")] string name,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.GetConstraintsAsync(schema, name, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Return outgoing and incoming foreign keys for a table.")]
    public static Task<CallToolResult> GetForeignKeys(
        SqlServerToolService service,
        [Description("Table name (optionally schema-qualified, e.g. dbo.TableName).")] string name,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.GetForeignKeysAsync(schema, name, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Search SQL module definitions by keyword and return snippets. Use get_module_definition with keyword/startLine for deeper inspection, or compare_local_to_db to confirm whether a local SQL file matches the database object.")]
    public static Task<CallToolResult> SearchSqlModules(
        SqlServerToolService service,
        [Description("Keyword text to search in sys.sql_modules.definition.")] string keyword,
        [Description("Object types to include: view, procedure, function, trigger.")] string[]? objectTypes = null,
        [Description("Maximum modules to return.")] int? limit = null,
        [Description("Opaque pagination cursor returned by a previous search_sql_modules call.")] string? cursor = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.SearchSqlModulesAsync(keyword, objectTypes, limit, cursor, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Return a known view, procedure, function, or trigger definition. Returns raw SQL by default (includeLineNumbers=false), or line-numbered text / selected slices when requested; definitionSha256 and definitionLength always reflect the complete raw stored SQL definition. Use find_objects first when existence or the exact name is uncertain.")]
    public static Task<CallToolResult> GetModuleDefinition(
        SqlServerToolService service,
        [Description("Module name (optionally schema-qualified, e.g. dbo.ProcName).")] string name,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Optional keyword. When no line range is supplied, only matching lines plus context are returned.")] string? keyword = null,
        [Description("Optional additional keywords. A line matching any keyword is selected.")] string[]? keywords = null,
        [Description("Optional 1-based start line. Use with endLine to return a slice.")] int? startLine = null,
        [Description("Optional 1-based end line. Defaults to the final line when startLine is supplied.")] int? endLine = null,
        [Description("Context lines around keyword matches. Defaults to 3 and is capped.")] int? contextLines = null,
        [Description("Optional context lines before each keyword match; overrides contextLines for the leading side.")] int? beforeLines = null,
        [Description("Optional context lines after each keyword match; overrides contextLines for the trailing side.")] int? afterLines = null,
        [Description("Maximum keyword matches to select before applying the line cap.")] int? maxMatches = null,
        [Description("Optional 1-based keyword-match occurrence to select.")] int? occurrence = null,
        [Description("Merge overlapping keyword windows. Defaults to true.")] bool collapseOverlaps = true,
        [Description("Format returned definition lines as compact 'lineNumber: text' lines without duplicating raw text or line object arrays.")] bool includeLineNumbers = false,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default,
        [Description("Return parameters, temp tables, table variables, CTEs, procedure calls and section line numbers instead of SQL. Incompatible with keyword, keywords, startLine and endLine.")] bool outline = false)
    {
        return service.GetModuleDefinitionAsync(
            schema,
            name,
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
            database,
            outline);
    }

    [McpServerTool(ReadOnly = true), Description("Statically validate a T-SQL module script without execution or writes. Defaults to summary output. Legacy readyToDeploy remains an alias of staticValidationPassed; conservative deploymentReady stays false until the target is compared (or confirmed missing).")]
    public static Task<CallToolResult> ValidateTsqlScript(
        SqlServerToolService service,
        [Description("T-SQL script text to validate. The script is never executed.")] string script,
        [Description("Optional source label used in the response.")] string? sourceName = null,
        [Description("Output detail: summary (default) or full. Full preserves resolved references, temp tables, table variables, and target parameters.")] string? detailLevel = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.ValidateTsqlScriptAsync(script, sourceName, detailLevel, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Read and statically validate one local .sql file without execution or writes. Defaults to summary output. For multiple modules or mixed deployment sets prefer verify_deployment_set. Legacy readyToDeploy remains static-only; use deploymentReady or validate_tsql with targetCheck for a target-aware safety decision.")]
    public static Task<CallToolResult> ValidateTsqlFile(
        SqlServerToolService service,
        [Description("Absolute local .sql file path.")] string filePath,
        [Description("Output detail: summary (default) or full. Full preserves the prior resolved-reference and temporary-object details.")] string? detailLevel = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.ValidateTsqlFileAsync(filePath, detailLevel, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Combined deployment safety check for one local SQL module file. Preserves static validation and returns targetComparison=inconclusive for recognized metadata-permission failures; otherwise reports target drift, complete diff risk metadata, and conservative deploymentReady without executing SQL or writing to the database.")]
    public static Task<CallToolResult> ValidateDeployment(
        SqlServerToolService service,
        [Description("Absolute local .sql file path containing CREATE OR ALTER for a procedure, function, view, or trigger.")] string filePath,
        [Description("Static-validation output detail: summary (default) or full.")] string? detailLevel = null,
        [Description("Diff output mode: summary (default), compact, or full.")] string? diffMode = null,
        [Description("Include returned diff hunk line text and the full nested comparison object. Defaults to false.")] bool includeDiff = false,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.ValidateDeploymentAsync(
            filePath,
            detailLevel,
            diffMode,
            includeDiff,
            cancellationToken,
            database);
    }

    [McpServerTool(ReadOnly = true), Description("Validate and compare an ordered deployment set of local SQL module files, returning exact/wrapper/format/comment/body changes plus target_missing and local_missing states independently per item.")]
    public static Task<CallToolResult> CompareModulesToFiles(
        SqlServerToolService service,
        [Description("Modules in deployment order, each with name, absolute filePath, and optional schema (defaults to dbo).")] DeploymentModuleInput[] modules,
        [Description("Diff output mode: summary, compact, or full. Defaults to summary for batch use.")] string? diffMode = null,
        [Description("Return only body mismatches, missing targets/files, and errors. Equivalent wrapper/format/comment variants are omitted.")] bool onlyMismatches = false,
        [Description("Include nested comparison/diff details. Defaults to false for summary mode and true otherwise.")] bool? includeDiff = null,
        [Description("Approximate total response token budget. Matching rows are omitted before mismatches when the budget is reached.")] int? maxTotalTokens = null,
        [Description("Optional item fields to return. Supported values include deploymentOrder, schema, name, filePath, status, deploymentState, matched, staticValidationState, warnings, localSyntaxValid, referencedObjectsValid, staticValidationPassed, deploymentReady, readyToDeploy, readyToDeploySemantics, readyToDeployDeprecated, targetDriftDetected, deploymentRisk, comparison, and diff.")] string[]? fields = null,
        [Description("Optional default target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.CompareModulesToFilesAsync(
            modules,
            diffMode,
            onlyMismatches,
            includeDiff,
            maxTotalTokens,
            fields,
            cancellationToken,
            database);
    }

    [McpServerTool(ReadOnly = true), Description("Verify tables, SQL modules, and allow-listed configuration patch files on one top-level connection and database. Split deployment sets by target. Returns deployed, not_deployed, partially_deployed, or definition_mismatch and defaults to differences only.")]
    public static Task<CallToolResult> VerifyDeploymentSet(
        SqlServerToolService service,
        [Description("Optional tables, each with name, absolute CREATE TABLE script filePath, and optional schema (defaults to dbo).")] DeploymentTableInput[]? tables = null,
        [Description("Optional SQL modules, each with name, absolute filePath, and optional schema (defaults to dbo).")] DeploymentModuleInput[]? modules = null,
        [Description("Optional allow-listed configuration patch SQL files.")] DeploymentConfigPatchInput[]? configPatches = null,
        [Description("Return only items that are not fully deployed/equivalent. Defaults to true.")] bool onlyMismatches = true,
        [Description("Include module diff and table/config details. Defaults to false.")] bool includeDiff = false,
        [Description("Approximate total response token budget. Defaults to 4000 and is capped.")] int? maxTotalTokens = null,
        [Description("Optional per-item fields to return; identifiers, kind, deploymentState, staticValidationState, warnings, and summary remain available by default.")] string[]? fields = null,
        [Description("Optional default target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.VerifyDeploymentSetAsync(
            tables,
            modules,
            configPatches,
            onlyMismatches,
            includeDiff,
            maxTotalTokens,
            fields,
            cancellationToken,
            database);
    }

    [McpServerTool(ReadOnly = true), Description("Analyze local temp table usage inside a stored procedure, function, trigger, or view definition, including CREATE TABLE, SELECT INTO, writes, reads, joins, and line numbers.")]
    public static Task<CallToolResult> AnalyzeModuleTempTables(
        SqlServerToolService service,
        [Description("Module name (optionally schema-qualified, e.g. dbo.ProcName).")] string name,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.AnalyzeModuleTempTablesAsync(schema, name, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Return incoming and/or outgoing SQL Server dependencies for an object using sys.sql_expression_dependencies plus text-search fallback for incoming module references.")]
    public static Task<CallToolResult> GetDependencies(
        SqlServerToolService service,
        [Description("Object name (optionally schema-qualified, e.g. dbo.ObjName).")] string name,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Dependency direction: incoming, outgoing, or both.")] string? direction = "both",
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.GetDependenciesAsync(schema, name, direction, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Find modules that call or reference a target object, separating confirmed sys.sql_expression_dependencies edges from static module matches and reporting caller transaction signals.")]
    public static Task<CallToolResult> GetCallers(
        SqlServerToolService service,
        [Description("Target object name (optionally schema-qualified, e.g. dbo.ObjName).")] string name,
        [Description("Target schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Caller module types to include: view, procedure, function, trigger.")] string[]? objectTypes = null,
        [Description("Maximum caller matches to return.")] int? limit = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.GetCallersAsync(schema, name, objectTypes, limit, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Find objects called or referenced by a SQL module, separating confirmed dependencies, static procedure calls, and dynamic-SQL warnings.")]
    public static Task<CallToolResult> GetCallees(
        SqlServerToolService service,
        [Description("Caller object name (optionally schema-qualified, e.g. dbo.ObjName).")] string name,
        [Description("Caller schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Maximum callee matches to return.")] int? limit = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.GetCalleesAsync(schema, name, limit, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Build a bounded SQL dependency graph from confirmed sys.sql_expression_dependencies edges.")]
    public static Task<CallToolResult> GetDependencyGraph(
        SqlServerToolService service,
        [Description("Root object name (optionally schema-qualified, e.g. dbo.ObjName).")] string name,
        [Description("Root object schema, defaults to dbo.")] string schema = "dbo",
        [Description("Traversal direction: callers, callees, or both.")] string direction = "both",
        [Description("Maximum graph depth, from 1 to 8.")] int maxDepth = 3,
        [Description("Maximum graph edges to return.")] int? limit = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.GetDependencyGraphAsync(schema, name, direction, maxDepth, limit, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Literal usage discovery for a table, column, procedure, function, or token. Returns confirmed dependencies and ranked identifier, dynamic-SQL, text, comment, or regex matches with source locations, context, confidence, and stable pagination.")]
    public static Task<CallToolResult> FindUsage(
        SqlServerToolService service,
        [Description("Object, column, or token name to search for.")] string name,
        [Description("Optional schema to prioritize two-part module matches.")] string? schema = null,
        [Description("Module object types to include: view, procedure, function, trigger.")] string[]? objectTypes = null,
        [Description("Match mode: exact_identifier, exact_text, contains, or regex. Omit for ranked matching that prioritizes confirmed dependencies and identifier matches.")] string? matchMode = null,
        [Description("Maximum matches to return on this page.")] int? limit = null,
        [Description("Opaque pagination cursor returned by a previous find_usage call.")] string? cursor = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.FindUsageAsync(name, schema, objectTypes, matchMode, limit, cursor, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Search low-code configuration text, keys and labels by keyword in enabled extensions. For a known menu or form use inspect_lowcode_page.")]
    public static Task<CallToolResult> SearchConfigText(
        SqlServerToolService service,
        [Description("Keyword text. Space-separated terms are matched independently.")] string keyword,
        [Description("Optional configured text search profile name. When omitted, all enabled profiles are searched.")] string? profile = null,
        [Description("Maximum matches to return; capped by server config.")] int? limit = null,
        [Description("Include full configured search target metadata in the response. Defaults to false to keep results compact.")] bool includeTargets = false,
        [Description("When true, only return rows whose usable/enabled/active-style column is true. Targets without such a column ignore this filter.")] bool usableOnly = false,
        [Description("Opaque pagination cursor returned by a previous search_config_text call.")] string? cursor = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.SearchConfigTextAsync(keyword, profile, limit, includeTargets, usableOnly, cursor, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Parse a local UI/configuration UPDATE patch and verify its current database state using only allow-listed textSearch targets and parameterized read-only lookups.")]
    public static Task<CallToolResult> VerifyConfigPatchFile(
        SqlServerToolService service,
        [Description("Absolute local .sql patch file path.")] string filePath,
        [Description("Optional textSearch profile used to restrict allowed targets.")] string? profile = null,
        [Description("Include bounded current and expected text values. Defaults to hashes and lengths only.")] bool includeValues = false,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.VerifyConfigPatchFileAsync(filePath, profile, includeValues, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Locate database and configured application consumers of a field, combining exact column discovery, module usage, and allow-listed page/low-code text search.")]
    public static Task<CallToolResult> FindFieldConsumers(
        SqlServerToolService service,
        [Description("Field or column name.")] string column,
        [Description("Optional schema for module matching.")] string? schema = null,
        [Description("Optional configured text-search profile.")] string? profile = null,
        [Description("Maximum results per source.")] int? limit = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.FindFieldConsumersAsync(column, schema, profile, limit, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Find configured pages or low-code entries that reference a table or view through allow-listed text-search targets.")]
    public static Task<CallToolResult> FindPageByTable(
        SqlServerToolService service,
        [Description("Table or view name, optionally schema-qualified.")] string name,
        [Description("Optional configured text-search profile.")] string? profile = null,
        [Description("Maximum configuration matches.")] int? limit = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.FindPageByTableAsync(name, profile, limit, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Find configured pages or low-code entries that reference a save procedure through allow-listed text-search targets.")]
    public static Task<CallToolResult> FindPageBySaveProcedure(
        SqlServerToolService service,
        [Description("Save procedure name, optionally schema-qualified.")] string name,
        [Description("Optional configured text-search profile.")] string? profile = null,
        [Description("Maximum configuration matches.")] int? limit = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.FindPageBySaveProcedureAsync(name, profile, limit, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Combine get_object_overview, get_dependencies, get_module_definition and describe_table in one database. Set connection and database once at the top. " +
        "Up to 20 parallel items. Dependencies are catalog only (both or outgoing). Overviews include columns, indexes and dependencies by default. " +
        "Also supports resolve_object, get_indexes, find_column, compare_module_to_file, compare_table_to_file and verify_config_patch_file.")]
    public static Task<CallToolResult> BatchMetadata(
        SqlServerToolService service,
        [Description("Invalid input rejects the batch. Runtime errors stay per item. Example: " +
            """[{"operation":"get_object_overview","name":"dbo.T","includeDependencies":false},{"operation":"get_dependencies","name":"dbo.V","direction":"outgoing"}]""")]
        MetadataBatchRequest[] requests,
        [Description("Physical database for every request. Split calls by database.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.BatchMetadataAsync(requests, cancellationToken, database);
    }

}

public sealed record DeploymentModuleInput(
    string Name,
    string FilePath,
    string Schema = "dbo");

public sealed record DeploymentTableInput(
    string Name,
    string FilePath,
    string Schema = "dbo",
    bool IncludeDescriptions = false);

public sealed record DeploymentConfigPatchInput(string FilePath, string? Profile = null);

public sealed record MetadataBatchRequest(
    string Operation,
    string? Schema = null,
    string? Name = null,
    string? Column = null,
    string? FilePath = null,
    string? Mode = null,
    string? Profile = null,
    string[]? Columns = null,
    bool? IncludeIndexes = null,
    bool? IncludeConstraints = null,
    bool? IncludeForeignKeys = null,
    bool? IncludeDefaults = null,
    bool? IncludeDescriptions = null,
    bool? IncludeValues = null,
    string[]? ObjectTypes = null,
    bool? Exact = null,
    int? Limit = null,
    string? Cursor = null,
    string? Keyword = null,
    string[]? Keywords = null,
    int? StartLine = null,
    int? EndLine = null,
    int? ContextLines = null,
    int? BeforeLines = null,
    int? AfterLines = null,
    int? MaxMatches = null,
    int? Occurrence = null,
    bool? CollapseOverlaps = null,
    bool? IncludeLineNumbers = null,
    string? DiffMode = null,
    int? MaxHunks = null,
    int? MaxDiffLinesPerSide = null,
    bool? IncludeDetails = null,
    int? MaxTotalTokens = null,
    string[]? Fields = null,
    string? ColumnPattern = null,
    bool? IncludeTriggers = null,
    bool Outline = false,
    bool? IncludeColumns = null,
    bool? IncludeDependencies = null,
    string? Direction = null);
