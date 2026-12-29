using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SqlServerMcp.Core;
using SqlServerMcp.Features.Metadata;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using static SqlServerMcp.Core.SearchPaging;
using static SqlServerMcp.Core.SqlText;
using static SqlServerMcp.Sql.ModuleSlices;
using static SqlServerMcp.Sql.UsageSearch;

namespace SqlServerMcp.Features.Catalog;

internal sealed class DependencyService(
    CompiledTarget options, SearchPaging paging, ObjectCatalogReader objectReader,
    DependencyReader dependencyReader, IModuleReader moduleReader)
{
    internal async Task<object> GetDependenciesAsync(
        string schema,
        string name,
        string? direction,
        CancellationToken cancellationToken,
        bool includeTextMatches = true)
    {
        var dbObject = await objectReader.GetObjectAsync(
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

    internal DependencyReads StartDependencyReads(
        DbObjectInfo dbObject, string normalizedDirection, bool includeTextMatches, CancellationToken cancellationToken)
    {
        // Defer the potentially expensive text search for catalog-only calls.
        var outgoing = normalizedDirection is "outgoing" or "both"
            ? dependencyReader.GetOutgoingDependenciesAsync(dbObject.ObjectId, cancellationToken) : null;
        var incoming = normalizedDirection is "incoming" or "both"
            ? dependencyReader.GetIncomingDependenciesAsync(dbObject.ObjectId, cancellationToken) : null;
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

    internal async Task<object> GetCallersAsync(
        string schema,
        string name,
        string[]? objectTypes,
        int? limit,
        CancellationToken cancellationToken)
    {
        var target = await objectReader.GetObjectAsync(
            schema,
            name,
            ["U", "V", "P", "PC", "FN", "IF", "TF", "FS", "FT", "TR"],
            cancellationToken);
        var effectiveLimit = options.Limits.ClampRows(limit);
        var allowedTypes = ObjectTypeMapper.MapModuleTypes(objectTypes).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dependencyTask = dependencyReader.LoadDependencyEdgesForObjectAsync(target.ObjectId, incoming: true, cancellationToken);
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

    internal async Task<object> GetCalleesAsync(
        string schema,
        string name,
        int? limit,
        CancellationToken cancellationToken)
    {
        var caller = await objectReader.GetObjectAsync(
            schema,
            name,
            ["V", "P", "PC", "FN", "IF", "TF", "FS", "FT", "TR"],
            cancellationToken);
        var effectiveLimit = options.Limits.ClampRows(limit);
        var dependencyTask = dependencyReader.LoadDependencyEdgesForObjectAsync(caller.ObjectId, incoming: false, cancellationToken);
        var moduleTask = moduleReader.ReadModuleAsync(caller.Schema, caller.Name, cancellationToken);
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

    internal async Task<object> GetDependencyGraphAsync(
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
        var effectiveLimit = options.Limits.ClampRows(limit);
        var root = await objectReader.GetObjectAsync(
            schema,
            name,
            ["U", "V", "P", "PC", "FN", "IF", "TF", "FS", "FT", "TR"],
            cancellationToken);
        var allEdges = await dependencyReader.LoadDependencyEdgesAsync(cancellationToken);
        return DependencyGraph.Build(root, allEdges, normalizedDirection, effectiveDepth, effectiveLimit);
    }

    internal async Task<object> FindUsageAsync(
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
        var effectiveLimit = options.Limits.ClampRows(limit);
        var fingerprint = ComputeSha256Hex(string.Join(
            "\n",
            name.Trim(),
            schema?.Trim() ?? string.Empty,
            effectiveMatchMode,
            string.Join(",", ObjectTypeMapper.MapModuleTypes(objectTypes))));
        var offset = paging.DecodeCursor(cursor, fingerprint);

        var dependencyTask = FindUsageDependencyMatchesAsync(name.Trim(), schema, objectTypes, cancellationToken);
        var columnTask = dependencyReader.FindUsageColumnMatchesAsync(name.Trim(), schema, cancellationToken);
        var moduleTask = FindUsageModuleMatchesAsync(
            name.Trim(),
            schema,
            objectTypes,
            effectiveMatchMode,
            cancellationToken);
        await Task.WhenAll(dependencyTask, columnTask, moduleTask);

        return BuildUsagePage(
            dependencyTask.Result.Concat(columnTask.Result).Concat(moduleTask.Result),
            name, schema, objectTypes, effectiveMatchMode, effectiveLimit, cursor, fingerprint, offset);
    }

    internal object BuildUsagePage(
        IEnumerable<UsageMatch> matches, string name, string? schema, string[]? objectTypes,
        string effectiveMatchMode, int effectiveLimit, string? cursor, string fingerprint, int offset)
    {
        var allMatches = matches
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
        var nextCursor = hasMore ? paging.EncodeCursor(nextOffset, fingerprint) : null;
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
                    connection = options.ConnectionName,
                    database = options.Database,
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

    private async Task<object[]> GetIncomingTextMatchesAsync(
        string name, int objectId, int limit, CancellationToken cancellationToken)
    {
        // Reuse the per-catalog snapshot shared with find_usage and caller analysis.
        // Literal matching avoids treating brackets and underscores as LIKE patterns.
        var modules = await dependencyReader.LoadModuleCatalogAsync(cancellationToken);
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
        var edges = await dependencyReader.LoadDependencyEdgesAsync(cancellationToken);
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

    private async Task<UsageMatch[]> FindUsageModuleMatchesAsync(
        string name,
        string? schema,
        string[]? objectTypes,
        string matchMode,
        CancellationToken cancellationToken)
    {
        var typeCodes = ObjectTypeMapper.MapModuleTypes(objectTypes);
        var catalog = await dependencyReader.LoadModuleCatalogAsync(cancellationToken);
        var candidates = catalog
            .Where(module => typeCodes.Contains(module.TypeCode, StringComparer.OrdinalIgnoreCase))
            .Where(module => matchMode == "regex"
                             || module.Definition.Contains(name, StringComparison.OrdinalIgnoreCase));
        return candidates
            .SelectMany(row => AnalyzeUsageMatches(row, name, schema, matchMode))
            .ToArray();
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
        var rows = (await dependencyReader.LoadModuleCatalogAsync(cancellationToken))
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

    private sealed record ModuleTransactionSignal(
        string Kind,
        int LineNumber,
        string Context);
}
