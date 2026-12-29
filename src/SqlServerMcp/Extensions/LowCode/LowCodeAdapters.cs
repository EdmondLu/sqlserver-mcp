using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Extensions.LowCode;

// Only these built-in descriptors supply identifiers. Database metadata can
// remove an unavailable column, never add an arbitrary column to a projection.
internal sealed record PageType(
    string Framework, string Kind, string Table, string[] Selectors, string[] Labels, Source[] Sources)
{
    public string Prefix => $"{Framework}:{Kind}";
    public string Reference(string id) => $"{Prefix}:id:{id}";
    public IEnumerable<string> Tables => Sources.Select(s => s.Table).Prepend(Table);
}

internal sealed record Source(
    string Table, string[] Columns, string[] Labels, string Key = "id", bool Indirect = false);

internal sealed record PageSelection(PageType[] Types, string? Key, bool ById, bool ByMenu = false)
{
    internal static PageSelection Resolve(IReadOnlyCollection<string> extensions, string? framework, string? pageRef = null)
    {
        var types = Frameworks.Enabled(extensions);
        if (!string.IsNullOrWhiteSpace(framework))
            types = types.Where(t => t.Framework.Equals(framework.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();

        string? key = null;
        var byId = false;
        var byMenu = false;
        if (pageRef != null)
        {
            key = pageRef.Trim();
            byMenu = key.StartsWith("menu:", StringComparison.OrdinalIgnoreCase);
            if (byMenu)
                key = key[5..].Trim();
            else if (key.Contains(':'))
            {
                var parts = key.Split(':', 4);
                types = types.Where(t => t.Framework.Equals(parts[0], StringComparison.OrdinalIgnoreCase)).ToArray();
                if (parts.Length >= 3)
                    types = types.Where(t => t.Kind.Equals(parts[1], StringComparison.OrdinalIgnoreCase)).ToArray();
                byId = parts.Length == 4;
                if (byId && parts[2] != "id")
                    throw InvalidPage();
                key = parts[^1].Trim();
            }
            if (key.Length == 0 || key.Length > (byMenu ? 4000 : 256) || key.Any(char.IsControl) || (byId && key.Contains(':')))
                throw InvalidPage();
        }
        if (types.Length == 0)
            throw new SqlMcpException(ErrorCodes.ConfigInvalid,
                "The requested low-code framework or page type is disabled, unknown or conflicts with pageRef.");
        return new PageSelection(types, key, byId, byMenu);
    }

    private static SqlMcpException InvalidPage() => new(ErrorCodes.ConfigInvalid,
        "Use a page key, a returned pageRef, or menu:<code, route or name>.");
}

internal static class Frameworks
{
    public static PageType[] Enabled(IReadOnlyCollection<string> extensions) =>
    [
        .. extensions.Contains("dep", StringComparer.Ordinal) ? DepAdapter.Types : [],
        .. extensions.Contains("dyncui", StringComparer.Ordinal) ? DyncUiAdapter.Types : []
    ];
}

internal sealed class Layout(Dictionary<string, HashSet<string>> tables)
{
    public bool Has(string table, string column) => tables.TryGetValue(table, out var columns) && columns.Contains(column);

    public string? First(string table, params string[] names) => names.FirstOrDefault(n => Has(table, n));

    public string[] Available(string table, IEnumerable<string> expected, List<string> missing)
    {
        if (!tables.ContainsKey(table))
        {
            if (!missing.Contains(table))
                missing.Add(table);
            return [];
        }
        var found = new List<string>();
        foreach (var column in expected)
        {
            if (Has(table, column))
                found.Add(column);
            else
                missing.Add($"{table}.{column}");
        }
        return found.ToArray();
    }
}

internal sealed record SourceJoin(string Sql, string Path, bool HasItem = false, bool HasItemUsable = false,
    bool ViaMenu = false);
