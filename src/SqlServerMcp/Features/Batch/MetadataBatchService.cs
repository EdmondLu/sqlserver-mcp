using System.Collections.Concurrent;
using System.Diagnostics;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Features.Catalog;
using SqlServerMcp.Features.Metadata;
using SqlServerMcp.Features.Validation;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using static SqlServerMcp.Core.SqlText;
using static SqlServerMcp.Sql.ModuleDiff;
using static SqlServerMcp.Sql.ModuleOutline;
using static SqlServerMcp.Sql.TableDescription;

namespace SqlServerMcp.Features.Batch;

internal sealed class MetadataBatchService(
    CompiledTarget options, SearchPaging paging, CatalogService catalog, DependencyService dependencyService,
    TableSchemaService tables, TableStructureReader structureReader, ModuleDefinitionService definitions,
    ILocalComparisonSource localComparison, IConfigPatchVerifier patches)
{
    internal Task<object> BatchMetadataAsync(
        MetadataBatchRequest[] requests,
        CancellationToken cancellationToken)
        => BatchMetadataCoreAsync(requests, cancellationToken, localComparison.ReadModuleAsync);

    internal async Task<object> BatchMetadataCoreAsync(
        MetadataBatchRequest[] requests,
        CancellationToken cancellationToken,
        Func<string, string, CancellationToken, Task<ModuleDefinitionInfo>> loadModule)
    {
        var database = options.Database;
        var prepared = PreflightBatch(requests, database);
        cancellationToken.ThrowIfCancellationRequested();
        // Only share source text inside this preflighted batch. Use ordinal keys even on
        // case-insensitive servers so distinct objects are never conflated on a CS database.
        var modules = new ConcurrentDictionary<(string Database, string Schema, string Name), Lazy<Task<ModuleDefinitionInfo>>>();
        Task<ModuleDefinitionInfo> ReadOnce(string schema, string name) =>
            modules.GetOrAdd((database, schema, name),
                key => new Lazy<Task<ModuleDefinitionInfo>>(() => loadModule(key.Schema, key.Name, cancellationToken))).Value;

        var stopwatch = Stopwatch.StartNew();
        var tasks = prepared
            .Select((item, index) => ExecuteMetadataBatchItemAsync(index, database, item, ReadOnce, cancellationToken))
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
        string itemDatabase,
        PreparedItem item,
        Func<string, string, Task<ModuleDefinitionInfo>> readModule,
        CancellationToken cancellationToken)
    {
        var (operation, request) = item;
        var schema = request.Schema ?? "dbo";
        try
        {
            object result = operation switch
            {
                "resolve_object" => await catalog.ResolveObjectAsync(
                    request.Name!,
                    request.Schema,
                    request.ObjectTypes,
                    request.Limit,
                    cancellationToken),
                "describe_table" => await tables.DescribeTableAsync(
                    schema,
                    request.Name!,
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
                "get_indexes" => await structureReader.GetIndexesAsync(
                    schema,
                    request.Name!,
                    cancellationToken),
                "get_object_overview" => await catalog.GetObjectOverviewAsync(
                    schema,
                    request.Name!,
                    request.IncludeColumns ?? true,
                    request.IncludeIndexes ?? true,
                    request.IncludeDependencies ?? true,
                    cancellationToken,
                    includeTextMatches: false),
                "get_dependencies" => await dependencyService.GetDependenciesAsync(
                    schema,
                    request.Name!,
                    request.Direction ?? "both",
                    cancellationToken,
                    includeTextMatches: false),
                "find_column" => await catalog.FindColumnAsync(
                    request.Column!,
                    request.Exact ?? true,
                    request.Limit,
                    request.Cursor,
                    cancellationToken),
                "get_module_definition" => definitions.ProjectModuleDefinition(
                    await readModule(schema, request.Name!),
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
                "compare_module_to_file" => await LocalCompareService.CompareModuleAsync(
                    itemDatabase, schema, request.Name!, request.FilePath!,
                    BuildDiffOutputOptions(request.ContextLines, request.DiffMode ?? "summary",
                        request.MaxHunks, request.MaxDiffLinesPerSide),
                    (s, n, _) => readModule(s, n), cancellationToken),
                "compare_table_to_file" => await LocalCompareService.CompareTableAsync(
                    localComparison, schema, request.Name!, request.FilePath!,
                    request.IncludeDetails ?? false,
                    request.IncludeDescriptions ?? false,
                    request.MaxTotalTokens,
                    request.Fields,
                    cancellationToken),
                "verify_config_patch_file" => await patches.VerifyConfigPatchFileAsync(
                    request.FilePath!,
                    request.Profile,
                    request.IncludeValues ?? false,
                    cancellationToken),
                _ => throw new UnreachableException($"Unexpected preflighted operation '{operation}'.")
            };
            return new MetadataBatchItemResult(index, request.Operation, itemDatabase, true, result, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SqlMcpException ex)
        {
            return new MetadataBatchItemResult(
                index,
                request.Operation,
                itemDatabase,
                false,
                null,
                new
                {
                    errorCode = ex.ErrorCode,
                    ex.Message,
                    ex.Detail,
                    hint = ex.Hint ?? Core.SqlErrorCatalog.BuildSqlErrorHint(ex.ErrorCode),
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
                request.Operation,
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

    private sealed record PreparedItem(string Operation, MetadataBatchRequest Request);

    // Resolve the entire batch on the bound target before starting any I/O. Execution
    // uses these same names and options, including the original operation spelling.
    private PreparedItem[] PreflightBatch(MetadataBatchRequest[] requests, string database)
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

        var prepared = new PreparedItem[requests.Length];
        for (var i = 0; i < requests.Length; i++)
        {
            try
            {
                prepared[i] = PrepareItem(requests[i] ?? throw V4Config.Invalid("Expected an object."), database);
            }
            catch (SqlMcpException error)
            {
                throw new SqlMcpException(error.ErrorCode, $"requests[{i}]: {error.Message}",
                    error.Detail, error.Hint, errorDetails: new { index = i, stage = "preflight" });
            }
        }
        return prepared;
    }

    private PreparedItem PrepareItem(MetadataBatchRequest item, string database)
    {
        var op = RequireBatchValue(item.Operation, "operation", null).Trim().ToLowerInvariant();
        ValidateBatchFields(item, op);
        if (op is "compare_module_to_file" or "compare_table_to_file" or "verify_config_patch_file")
        {
            var path = RequireBatchValue(item.FilePath, "filePath", op);
            if (!Path.IsPathFullyQualified(path) || path.Contains('\0'))
                throw V4Config.Invalid("filePath must be an absolute path.");
        }

        if (op == "verify_config_patch_file")
        {
            options.Policy.RequireLowCode();
            return new(op, item);
        }
        if (op == "find_column")
        {
            var column = RequireBatchValue(item.Column ?? item.Name, "column", op);
            if (item.Name != null && item.Name != column)
                throw V4Config.Invalid("Specify column or its name alias, not conflicting values.");
            paging.DecodeCursor(item.Cursor, CatalogService.FindColumnFingerprint(column, item.Exact ?? true));
            return new(op, item with { Column = column });
        }

        var name = RequireBatchValue(item.Name, "name", op);
        var target = options.ResolveOptionalQualifiedObject(database, item.Schema, name);
        RequireBatchValue(target.Name, "name", op);
        switch (op)
        {
            case "get_object_overview":
            case "get_dependencies":
                // GetObjectAsync binds both identifiers as nvarchar(128).
                if (target.Name.Length > 128 || target.Name.Contains('\0') ||
                    target.Schema is { } schema && (schema.Length is 0 or > 128 || schema.Contains('\0')))
                    throw V4Config.Invalid("Object reference contains an invalid identifier.");
                if (item.Direction != null && item.Direction.Trim().ToLowerInvariant() is not ("both" or "outgoing"))
                    throw V4Config.Invalid("direction must be both or outgoing.");
                break;
            case "resolve_object":
                if (!IsSafeIdentifier(target.Schema ?? "dbo") || !IsSafeIdentifier(target.Name))
                    throw V4Config.Invalid("Object reference contains an invalid identifier.");
                ObjectTypeMapper.MapAllTypes(item.ObjectTypes);
                break;
            case "describe_table":
                BuildDescribeTablePreset(item.Mode);
                break;
            case "get_module_definition":
                ValidateModuleSelection(item.Outline, item.Keyword, item.Keywords, item.StartLine, item.EndLine, item.Occurrence);
                break;
            case "compare_module_to_file":
                BuildDiffOutputOptions(item.ContextLines, item.DiffMode, item.MaxHunks, item.MaxDiffLinesPerSide);
                break;
        }
        return new(op, item with { Schema = target.Schema, Name = target.Name });
    }

    // The shared request record is a union. Reject values that the selected operation would silently ignore.
    private static void ValidateBatchFields(MetadataBatchRequest item, string op)
    {
        var unused = op switch
        {
            "find_column" => item with { Column = null, Name = null, Limit = null, Cursor = null, Exact = null },
            "verify_config_patch_file" => item with { FilePath = null, Profile = null, IncludeValues = null },
            "get_indexes" => item with { Schema = null, Name = null },
            "get_dependencies" => item with { Schema = null, Name = null, Direction = null },
            "get_object_overview" => item with
            {
                Schema = null, Name = null, IncludeColumns = null, IncludeIndexes = null, IncludeDependencies = null
            },
            "resolve_object" => item with { Schema = null, Name = null, ObjectTypes = null, Limit = null },
            "describe_table" => item with
            {
                Schema = null, Name = null, Mode = null, Columns = null, ColumnPattern = null, IncludeIndexes = null,
                IncludeConstraints = null, IncludeForeignKeys = null, IncludeDefaults = null, IncludeDescriptions = null,
                IncludeTriggers = null
            },
            "get_module_definition" => item with
            {
                Schema = null, Name = null, Keyword = null, Keywords = null, StartLine = null, EndLine = null,
                ContextLines = null, BeforeLines = null, AfterLines = null, MaxMatches = null, Occurrence = null,
                CollapseOverlaps = null, IncludeLineNumbers = null, Outline = false
            },
            "compare_module_to_file" => item with
            {
                Schema = null, Name = null, FilePath = null, ContextLines = null, DiffMode = null,
                MaxHunks = null, MaxDiffLinesPerSide = null
            },
            "compare_table_to_file" => item with
            {
                Schema = null, Name = null, FilePath = null, IncludeDetails = null, IncludeDescriptions = null,
                MaxTotalTokens = null, Fields = null
            },
            _ => throw V4Config.Invalid("Unknown metadata operation.")
        };
        if (unused != new MetadataBatchRequest(item.Operation))
            throw V4Config.Invalid($"Unexpected field for batch operation '{op}'.");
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

    private sealed record MetadataBatchItemResult(
        int Index,
        string Operation,
        string Database,
        bool Ok,
        object? Result,
        object? Error);
}
