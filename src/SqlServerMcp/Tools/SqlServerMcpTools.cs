using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SqlServerMcp.Tools;

[McpServerToolType]
public static class SqlServerMcpTools
{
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
