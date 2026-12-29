using System.Globalization;
using System.Text.Json;
using SqlServerMcp.Core;
using SqlServerMcp.Features.Metadata;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using static SqlServerMcp.Core.SearchPaging;
using static SqlServerMcp.Core.SqlText;
using static SqlServerMcp.Sql.ObjectModels;
using static SqlServerMcp.Sql.ObjectNames;
using static SqlServerMcp.Sql.TableDescription;
using static SqlServerMcp.Sql.UsageSearch;

namespace SqlServerMcp.Features.Catalog;

internal sealed class CatalogService(
    CompiledTarget options, SearchPaging paging, ObjectCatalogReader objectReader,
    ColumnProfileReader columnReader, TableStructureReader structureReader,
    ModuleReader moduleReader, DependencyService dependencyService)
{
    private static readonly string[] ModuleSearchNextActions =
    [
        "Use get_module_definition with keywords or startLine/endLine and includeLineNumbers=true.",
        "Compare an exact local SQL file with compare_local_to_db and an absolute filePath.",
        "To find candidates, supply an absolute root and project-specific excludePatterns. Check the paths before comparing."
    ];

    internal static FindObjectsFilter BuildFindObjectsFilter(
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

        var objectTypeCodes = ObjectTypeMapper.MapObjectTypes(objectTypes);
        var fingerprint = ComputeSha256Hex(JsonSerializer.Serialize(new
        {
            tool = "find_objects",
            keyword,
            objectTypeCodes,
            modifiedSince,
            sortBy
        }));

        DateTimeOffset? since = null;
        if (modifiedSince is not null)
        {
            string[] formats = ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];
            if (!DateTimeOffset.TryParseExact(modifiedSince, formats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var parsed))
            {
                throw new SqlMcpException(ErrorCodes.ConfigInvalid, "modifiedSince must be an ISO 8601 date or timestamp.");
            }
            since = parsed;
        }

        return new(keyword, objectTypes, objectTypeCodes, modifiedSince, since, sortBy, fingerprint);
    }

    internal async Task<object> FindObjectsAsync(
        string? keyword = null,
        string[]? objectTypes = null,
        int? limit = null,
        string? cursor = null,
        CancellationToken cancellationToken = default,
        string? modifiedSince = null,
        string? sortBy = null)
    {
        var query = BuildFindObjectsFilter(keyword, objectTypes, modifiedSince, sortBy);
        var effectiveLimit = options.Limits.ClampRows(limit);
        var offset = paging.DecodeCursor(cursor, query.Fingerprint);
        var rows = await objectReader.ReadObjectMatchesAsync(query, offset, effectiveLimit, cancellationToken);

        return BuildFindObjectsPage(rows, query, effectiveLimit, cursor, offset);
    }

    internal object BuildFindObjectsPage(
        IReadOnlyList<ObjectMatchRow> rows, FindObjectsFilter query, int effectiveLimit, string? cursor, int offset)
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
        var nextCursor = hasMore ? paging.EncodeCursor(nextOffset, query.Fingerprint) : null;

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
                ? new { connection = options.ConnectionName, database = options.Database,
                    query.Keyword, query.ObjectTypes, query.ModifiedSince, query.SortBy, limit = effectiveLimit, cursor = nextCursor }
                : null,
            hint
        };
    }

    internal async Task<object> ResolveObjectAsync(
        string name,
        string? schema,
        string[]? objectTypes,
        int? limit,
        CancellationToken cancellationToken)
    {
        var (requestedSchema, requestedName, candidates, scannedObjectCount, scanTruncated) =
            await objectReader.ReadObjectCandidatesAsync(name, schema, objectTypes, limit, cancellationToken);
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
            scannedObjectCount,
            scanTruncated,
            hint = exact is null
                ? "Use a high-ranked candidate, then inspect it with get_object_overview or describe_table."
                : null
        };
    }

    internal static string FindColumnFingerprint(string column, bool exact) =>
        ComputeSha256Hex($"find_column\n{column}\n{exact}");

    internal async Task<object> FindColumnAsync(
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

        var effectiveLimit = options.Limits.ClampRows(limit);
        var fingerprint = FindColumnFingerprint(column, exact);
        var offset = paging.DecodeCursor(cursor, fingerprint);
        var rows = await columnReader.ReadColumnMatchesAsync(column, exact, offset, effectiveLimit + 1, cancellationToken);
        var items = rows.Take(effectiveLimit).Select(row => new
        {
            row.Schema,
            row.ObjectName,
            objectType = ObjectTypeMapper.ToPublicType(row.ObjectType),
            row.ObjectTypeDesc,
            row.ColumnName,
            row.DataType,
            maxLengthBytes = NormalizeMaxLengthBytes(row.MaxLength),
            maxLengthCharacters = NormalizeMaxLengthCharacters(row.MaxLength, row.DataType),
            row.Precision,
            row.Scale,
            row.Nullable,
            row.Ordinal,
            row.Description
        }).ToArray();
        var hasMore = rows.Count > effectiveLimit;
        var nextCursor = hasMore ? paging.EncodeCursor(offset + items.Length, fingerprint) : null;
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
                ? new { connection = options.ConnectionName, database = options.Database,
                    column, exact, limit = effectiveLimit, cursor = nextCursor }
                : null,
            hint
        };
    }

    internal async Task<object> GetObjectOverviewAsync(
        string schema,
        string name,
        bool includeColumns,
        bool includeIndexes,
        bool includeDependencies,
        CancellationToken cancellationToken,
        bool includeTextMatches = true)
    {
        var structureResolution = MapStructureObjectName(name) is not null
            ? await objectReader.GetStructureObjectAsync(schema, name, cancellationToken)
            : null;
        var dbObject = structureResolution?.Object
            ?? await objectReader.GetObjectAsync(
                schema,
                name,
                ["U", "V", "P", "PC", "FN", "IF", "TF", "FS", "FT", "TR"],
                cancellationToken);

        var id = dbObject.ObjectId;
        return await BuildObjectOverviewAsync(
            dbObject, structureResolution is null ? null : BuildResolutionInfo(structureResolution),
            () => objectReader.GetStorageSummaryAsync(id, cancellationToken),
            async () => new OverviewStructure(
                includeColumns ? await structureReader.GetColumnsAsync(id, cancellationToken) : null,
                includeIndexes ? await structureReader.GetIndexesCoreAsync(id, cancellationToken) : null,
                await structureReader.GetConstraintsCoreAsync(id, cancellationToken),
                await structureReader.GetForeignKeysCoreAsync(id, cancellationToken),
                await structureReader.GetTriggersCoreAsync(id, cancellationToken)),
            includeDependencies
                ? () => dependencyService.StartDependencyReads(dbObject, "both", includeTextMatches, cancellationToken)
                : null,
            cancellationToken);
    }

    internal sealed record OverviewStructure(
        object[]? Columns, object[]? Indexes, object Constraints, object[] ForeignKeys, object[] Triggers);

    internal static async Task<object> BuildObjectOverviewAsync(
        DbObjectInfo dbObject, object? resolution,
        Func<Task<object?>> readStorage,
        Func<Task<OverviewStructure>> readStructure,
        Func<DependencyService.DependencyReads>? readDependencies,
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

    internal async Task<object> ProfileColumnAsync(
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
        var resolution = await objectReader.GetStructureObjectAsync(schema, name, cancellationToken);
        var dbObject = resolution.Object;
        var metadata = await columnReader.ReadProfileColumnMetadataAsync(dbObject.ObjectId, column, cancellationToken)
            ?? throw new SqlMcpException(
                ErrorCodes.ColumnNotFound,
                $"Column '{dbObject.Schema}.{dbObject.Name}.{column}' was not found.");

        var declaredMaxCharacters = NormalizeMaxLengthCharacters(metadata.MaxLength, metadata.DataType);
        var aggregate = await columnReader.ReadColumnStatisticsAsync(
            dbObject, column, declaredMaxCharacters, normalizedFormat, cancellationToken);
        var distribution = await columnReader.ReadColumnLengthsAsync(dbObject, column, cancellationToken);
        var samples = effectiveSampleLimit == 0
            ? []
            : await columnReader.ReadColumnSamplesAsync(dbObject, column, effectiveSampleLimit, cancellationToken);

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

    internal async Task<object> SearchSqlModulesAsync(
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
        var effectiveLimit = options.Limits.ClampRows(limit);
        var fingerprint = ComputeSha256Hex($"search_sql_modules\n{keyword}\n{string.Join(",", objectTypeCodes)}");
        var offset = paging.DecodeCursor(cursor, fingerprint);
        // Project while reading so a page does not retain all of its module definitions.
        var rows = await moduleReader.ReadModuleMatchesAsync(
            terms, objectTypeCodes, offset, effectiveLimit + 1,
            module => new
            {
                module.Schema,
                module.Name,
                module.Type,
                module.TypeDesc,
                matchedSnippet = BuildSnippet(module.Definition, terms[0]),
                module.ModifyDate
            },
            cancellationToken);

        var items = rows.Take(effectiveLimit).ToArray();
        var hasMore = rows.Count > effectiveLimit;
        var nextCursor = hasMore ? paging.EncodeCursor(offset + items.Length, fingerprint) : null;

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
                ? new { connection = options.ConnectionName, database = options.Database,
                    keyword, objectTypes, limit = effectiveLimit, cursor = nextCursor }
                : null,
            hint,
            nextActions = ModuleSearchNextActions
        };
    }
}
