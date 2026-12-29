using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using static SqlServerMcp.Sql.ColumnSuggestions;

namespace SqlServerMcp.Sql;

internal static class ReferenceScope
{

    internal static ReferencedObjectScopeResolution ResolveReferencedObjectScope(
        IReadOnlyList<(string? Database, string? Schema, string Name)> referencedObjects,
        CompiledTarget options)
    {
        // Cross-database SELECT never authorizes a metadata lookup on a sibling target.
        var objects = new List<(string? Schema, string Name)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allowedReferences = new List<(string? Database, string? Schema, string Name)>();
        var skippedNotes = new List<string>();
        var seenSkippedNotes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var obj in referencedObjects.Take(MaxReferencedObjectsForErrorSuggestions))
        {
            if (!string.IsNullOrWhiteSpace(obj.Database))
            {
                var requestedDb = MetadataIdentifier.NormalizeIdentifier(obj.Database);
                if (!requestedDb.Equals(options.Database, StringComparison.OrdinalIgnoreCase))
                {
                    var display = FormatObjectDisplayName(requestedDb, obj.Schema, obj.Name, options.Database);
                    var reason = DatabasePolicy.SystemDatabases.Contains(requestedDb)
                        ? "is blocked by allowSystemDatabases=false" : "is outside the bound target";
                    var note = $"Skipped column lookup for {display}: database '{requestedDb}' {reason}.";
                    if (seenSkippedNotes.Add(note)) skippedNotes.Add(note);
                    continue;
                }
            }

            if (seen.Add($"{obj.Schema ?? "*"}.{obj.Name}"))
            {
                objects.Add((obj.Schema, obj.Name));
                allowedReferences.Add((options.Database, obj.Schema, obj.Name));
            }
        }

        return new ReferencedObjectScopeResolution(objects, allowedReferences, skippedNotes);
    }
}

internal sealed record ReferencedObjectScopeResolution(
    IReadOnlyList<(string? Schema, string Name)> Objects,
    IReadOnlyList<(string? Database, string? Schema, string Name)> AllowedReferences,
    IReadOnlyList<string> SkippedNotes);
