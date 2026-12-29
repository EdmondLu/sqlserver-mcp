using System.Data;
using SqlServerMcp.Configuration;
using static SqlServerMcp.Sql.ColumnSuggestions;

namespace SqlServerMcp.Sql;

internal static class ReferenceScope
{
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
}

internal sealed record ReferencedObjectScopeResolution(
    IReadOnlyList<ReferencedDatabaseBatch> AllowedBatches,
    IReadOnlyList<(string? Database, string? Schema, string Name)> AllowedReferences,
    IReadOnlyList<string> SkippedNotes);
