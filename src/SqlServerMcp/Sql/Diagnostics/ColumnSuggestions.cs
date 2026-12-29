using System.Data;
using SqlServerMcp.Configuration;
using static SqlServerMcp.Sql.ErrorReferences;
using static SqlServerMcp.Sql.ObjectNames;
using static SqlServerMcp.Sql.ReferenceScope;

namespace SqlServerMcp.Sql;

internal static class ColumnSuggestions
{
    internal const int InlineTableColumnLimit = 60;

    internal const int InlineTotalColumnLimit = 120;

    internal const double ReferencedColumnCandidateThreshold = 0.52;

    internal const double HighSimilarityColumnThreshold = 0.65;

    internal const double UnscopedColumnCandidateThreshold = 0.45;

    internal const int MaxReferencedObjectsForErrorSuggestions = 16;

    internal const int MaxInvalidColumnsForErrorSuggestions = 10;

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

    internal static string FormatObjectDisplayName(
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
}
