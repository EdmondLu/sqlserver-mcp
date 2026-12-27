using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace SqlServerMcp.Extensions.LowCode;

internal sealed record PageMenu(string? Id, string? Code, string? Name, string? Route, string MatchedBy);

internal sealed record MenuTarget(string Kind, string Key, string? AppCode = null)
{
    public string MatchedBy => Kind switch { "form" => "formNo", "query" => "queryNo", _ => "menu_route" };
    public string Column => Kind switch { "form" => "no", "query" => "query_no", _ => "page_name" };
}

internal sealed record MenuCandidate(string? Id, string? Code, string? Name, string? Route, MenuTarget[] Targets)
{
    public void Attach(LowCodePage page, MenuTarget target)
    {
        var menu = new PageMenu(Id, Code, Name, Route, target.MatchedBy);
        if (!page.Menus.Contains(menu))
            page.Menus.Add(menu);
    }
}

internal static class LowCodeMenus
{
    private const string Table = LowCodeSql.Menu;
    private static readonly string[] ParameterColumns =
        ["menu_params", "menu_param", "menu_parameters", "menu_parameter", "route_params", "parameters"];

    private static string? MenuKey(LowCodePage page) =>
        page.Labels.GetValueOrDefault(page.Kind switch { "query" => "query_no", "form" => "no", _ => "page_name" });

    internal static LowCodeCommand? Query(Layout layout, LowCodePage[] pages, int limit, List<string> missing,
        string? lookup = null, int skip = 0)
    {
        var route = layout.Has(Table, "menu_route");
        var args = ParameterColumns.Where(c => layout.Has(Table, c)).ToList();
        if (!route)
            missing.Add($"{Table}.menu_route");
        if (args.Count == 0 && pages.Any(p => p.Framework == "dep"))
            missing.Add($"{Table} (menu parameters)");
        if (route)
            args.Add("menu_route");

        var properties = layout.Available(Table, ["id", "menu_code", "menu_name"], missing);
        var parameters = new List<SqlParameter>();
        string predicate;
        if (lookup != null)
        {
            var matches = properties.Where(c => c != "id")
                .Select(c => $"CONVERT(nvarchar(max),m.[{c}])=@menu").ToList();
            if (route)
            {
                const string url = "CONVERT(nvarchar(max),m.[menu_route])";
                matches.Add($"{url}=@menu");
                if (!lookup.Contains('?') && !lookup.Contains('#'))
                    matches.Add($"LEFT({url},PATINDEX(N'%[?#]%',COALESCE({url},N'')+N'?')-1)=@menu");
            }
            if (matches.Count == 0)
                return null;
            parameters.Add(new SqlParameter("@menu", SqlDbType.NVarChar, 4000) { Value = lookup });
            predicate = string.Join(" OR ", matches);
        }
        else
        {
            var keys = new HashSet<string>();
            foreach (var page in pages)
            {
                var key = MenuKey(page);
                if (string.IsNullOrWhiteSpace(key))
                    continue;
                keys.Add(key);
                if (page.Framework == "dyncui")
                    keys.Add(Uri.EscapeDataString(key));
            }
            if (keys.Count == 0 || args.Count == 0)
                return null;
            // Escaping a 256-character page name can exceed the usual 512 units.
            parameters.AddRange(keys.Select((key, i) => new SqlParameter($"@k{i}", SqlDbType.NVarChar, 4000) { Value = key }));
            var needles = string.Join(",", parameters.Select(p => $"({p.ParameterName})"));
            var filter = string.Join(" OR ", args.Select(c => $"CHARINDEX(k.needle,CONVERT(nvarchar(max),m.[{c}]))>0"));
            predicate = $"EXISTS (SELECT 1 FROM (VALUES {needles}) AS k(needle) WHERE {filter})";
        }

        var fields = properties.Concat(args).ToArray();
        var columns = fields.Select(c => $"LEFT(CONVERT(nvarchar(max),m.[{c}]),4001) AS [{c}]");
        var order = properties.Contains("id") ? "m.[id]" : string.Join(", ", fields.Select(c =>
            $"CONVERT(nvarchar(max),m.[{c}]) COLLATE Latin1_General_100_BIN2"));
        parameters.Add(new SqlParameter("@skip", SqlDbType.Int) { Value = skip });
        parameters.Add(new SqlParameter("@take", SqlDbType.Int) { Value = limit + 1 });
        return new LowCodeCommand($"""
            SELECT {string.Join(", ", columns)}
            FROM dbo.[{Table}] m
            WHERE {predicate}
            ORDER BY {order} OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
            """, parameters.ToArray());
    }

    internal static MenuCandidate Parse(LowCodeRow row, List<string> issues)
    {
        var targets = new HashSet<MenuTarget>();
        var route = row.Get("menu_route");
        var path = route?.Length <= 4000 ? route.Split('?', '#')[0] : null;
        foreach (var pair in row.Where(p => p.Value?.Length > 4000))
            issues.Add($"{Table}.{pair.Key} clipped");

        if (path?.Contains("/DyncUI/", StringComparison.OrdinalIgnoreCase) == true)
        {
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 4 && parts[^4].Equals("DyncUI", StringComparison.OrdinalIgnoreCase))
            {
                var name = Uri.UnescapeDataString(parts[^1]);
                var suffix = name.LastIndexOf("_uuid_", StringComparison.OrdinalIgnoreCase);
                if (suffix > 0 && Guid.TryParse(name[(suffix + 6)..], out _))
                    name = name[..suffix];
                Add(new("page", name, Uri.UnescapeDataString(parts[^2])));
            }
            else
                issues.Add("Unrecognized DyncUI route");
        }

        foreach (var column in ParameterColumns.Append("menu_route"))
        {
            var raw = row.Get(column)?.Trim();
            if (string.IsNullOrEmpty(raw) || raw.Length > 4000)
                continue;
            if (raw.StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    foreach (var entry in doc.RootElement.EnumerateObject())
                        if (entry.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                            Parameter(entry.Name, entry.Value.ToString());
                }
                catch (JsonException)
                {
                    issues.Add($"{Table}.{column} invalid JSON");
                }
            }
            else
            {
                foreach (var param in raw.Split('?', '&', '#'))
                {
                    var parts = param.Split('=', 2);
                    if (parts.Length == 2)
                        Parameter(Uri.UnescapeDataString(parts[0]), Uri.UnescapeDataString(parts[1]));
                }
            }
        }
        return new(row.Get("id"), row.Get("menu_code"), row.Get("menu_name"), path, targets.ToArray());

        void Parameter(string key, string value)
        {
            if (key.Equals("formNo", StringComparison.OrdinalIgnoreCase))
                Add(new("form", value.Trim()));
            if (key.Equals("queryNo", StringComparison.OrdinalIgnoreCase))
                Add(new("query", value.Trim()));
        }

        void Add(MenuTarget target)
        {
            if (target.Key.Length is 0 or > 256 || target.Key.Any(char.IsControl) ||
                target.AppCode is { Length: > 256 } || target.AppCode?.Any(char.IsControl) == true)
                issues.Add($"Invalid {target.MatchedBy} target");
            else
                targets.Add(target);
        }
    }

    internal static void Attach(LowCodeRow row, LowCodePage[] pages, SourceCoverage coverage, int limit)
    {
        var menu = Parse(row, coverage.Issues);
        var matched = false;
        foreach (var target in menu.Targets)
        foreach (var page in pages)
        {
            if (target.Kind != page.Kind || !target.Key.Equals(MenuKey(page), StringComparison.OrdinalIgnoreCase))
                continue;
            if (target.AppCode != null &&
                !target.AppCode.Equals(page.Labels.GetValueOrDefault("app_code"), StringComparison.OrdinalIgnoreCase))
                continue;
            if (coverage.Rows == limit)
            {
                coverage.Truncated = true;
                return;
            }
            matched = true;
            menu.Attach(page, target);
        }
        if (matched)
            coverage.Rows++;
    }
}
