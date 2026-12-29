using SqlServerMcp.Configuration;
using SqlServerMcp.Core;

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
            throw V4Config.Invalid("Use kind=module or kind=table with filePath.");
        if ((filePath is null) == (root is null))
            throw V4Config.Invalid("Provide exactly one absolute filePath for comparison or root for module discovery.");
        if (kind == "table" && root is not null)
            throw V4Config.Invalid("Table comparison requires an absolute filePath. Omit root.");
        var path = filePath ?? root!;
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || !Path.IsPathFullyQualified(path))
            throw V4Config.Invalid($"Use an absolute {(root is null ? "filePath" : "root")} on the MCP host.");
        MetadataIdentifier.Validate(schema, nameof(schema));
        MetadataIdentifier.Validate(name, nameof(name));
        if (root is null) Reject(Discovery, "root for module discovery");
        if (root is not null || kind != "module") Reject(Module, "filePath with kind=module");
        if (root is not null || kind != "table") Reject(Table, "filePath with kind=table");
        return path;

        void Reject(string[] keys, string required)
        {
            if (keys.FirstOrDefault(supplied.Contains) is { } key)
                throw V4Config.Invalid($"'{key}' requires {required}. Omit it for this operation.");
        }
    }
}
