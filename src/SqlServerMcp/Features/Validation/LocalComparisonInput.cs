using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Features.Validation;

internal static class LocalComparisonInput
{
    private static readonly string[] Discovery = ["patterns", "excludePatterns", "maxCandidates"];
    private static readonly string[] Module = ["contextLines", "diffMode", "maxHunks", "maxDiffLinesPerSide"];
    private static readonly string[] Table = ["includeDetails", "includeDescriptions", "maxTotalTokens", "fields"];

    // Check supplied keys before applying defaults. An explicit false still selects a table-only option.
    internal static string Validate(string kind, string? filePath, string? root, string schema, string name,
        ICollection<string> supplied)
    {
        if (kind is not ("module" or "table"))
        {
            var hint = "Use kind=module (default) for procedures, views, functions and triggers. Tables need kind=table and filePath.";
            if (root is not null && filePath is null)
                hint += Omit("With root", Module.Concat(Table));
            else if (filePath is not null && root is null)
            {
                // The caller still has to choose the kind. Do not silently reinterpret it.
                hint += Omit("With filePath", Discovery) + Omit("For kind=module", Table);
                if (supplied.Contains("diffMode")) hint += " " + ModuleDiff.DiffModeHint;
                hint += Omit("For kind=table", Module);
            }
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Use kind=module or kind=table with filePath.", hint: hint);
        }
        if ((filePath is null) == (root is null))
            throw V4Config.Invalid("Provide exactly one absolute filePath for comparison or root for module discovery.");
        if (kind == "table" && root is not null)
        {
            var hint = Omit("For kind=table", Discovery.Concat(Module));
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Table comparison requires an absolute filePath. Omit root.",
                hint: hint.Length == 0 ? null : hint.TrimStart());
        }
        var path = filePath ?? root!;
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || !Path.IsPathFullyQualified(path))
            throw V4Config.Invalid($"Use an absolute {(root is null ? "filePath" : "root")} on the MCP host.");
        MetadataIdentifier.Validate(schema, nameof(schema));
        MetadataIdentifier.Validate(name, nameof(name));
        // Keep the original first error, but let the caller fix the entire request in one retry.
        string? firstError = null;
        List<string>? conflicts = null;
        if (root is null) Collect(Discovery, "root for module discovery");
        if (root is not null || kind != "module") Collect(Module, "filePath with kind=module");
        if (root is not null || kind != "table") Collect(Table, "filePath with kind=table");
        if (conflicts is not null)
        {
            var hint = $"Omit {string.Join(", ", conflicts)}.";
            if (root is null && kind == "module") hint += " " + ModuleDiff.DiffModeHint;
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, firstError!, hint: hint);
        }
        return path;

        string Omit(string mode, IEnumerable<string> keys)
        {
            var extra = keys.Where(supplied.Contains).ToArray();
            return extra.Length == 0 ? "" : $" {mode}, omit {string.Join(", ", extra)}.";
        }

        void Collect(string[] keys, string required)
        {
            foreach (var key in keys)
            {
                if (!supplied.Contains(key)) continue;
                firstError ??= $"'{key}' requires {required}. Omit it for this operation.";
                (conflicts ??= []).Add(key);
            }
        }
    }
}
