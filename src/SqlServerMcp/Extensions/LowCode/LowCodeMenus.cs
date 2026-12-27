using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace SqlServerMcp.Extensions.LowCode;

internal sealed record PageMenu(string? Id, string? Code, string? Name, string? Route, string MatchedBy);

internal sealed record MenuTarget(string Kind, string Key, string? AppCode = null)
{
    public string MatchedBy { get; init; } = Kind switch { "form" => "formNo", "query" => "queryNo", _ => "menu_route" };

    // Different menu formats can point to the same page. Look it up only once.
    public bool Equals(MenuTarget? other) =>
        other != null && Kind == other.Kind && Key == other.Key && AppCode == other.AppCode;
    public override int GetHashCode() => HashCode.Combine(Kind, Key, AppCode);

    public string Column => Kind switch { "form" => "no", "query" => "query_no", _ => "page_name" };
}

internal sealed record MenuCandidate(string? Id, string? Code, string? Name, string? Route, MenuTarget[] Targets)
{
    public void Attach(LowCodePage page, MenuTarget target)
    {
        var matchedBy = target.Kind == "page" ? Targets.First(t => t == target).MatchedBy : target.MatchedBy;
        var menu = new PageMenu(Id, Code, Name, Route, matchedBy);
        if (!page.Menus.Contains(menu))
            page.Menus.Add(menu);
    }
}

internal static class LowCodeMenus
{
    private const string Table = LowCodeSql.Menu;
    private const int TargetLimit = 100; // One reverse lookup batch.
    private const string ParameterCode = "pp.[param_code] COLLATE Latin1_General_100_CI_AS";
    private const string ParameterValue = "LTRIM(RTRIM(CONVERT(nvarchar(max),mp.[param_value])))";
    private static readonly string[] ParameterColumns =
        ["menu_params", "menu_param", "menu_parameters", "menu_parameter", "route_params", "parameters"];

    private static string? MenuKey(LowCodePage page) =>
        page.Labels.GetValueOrDefault(page.Kind switch { "query" => "query_no", "form" => "no", _ => "page_name" });

    internal static LowCodeCommand? Query(Layout layout, LowCodePage[] pages, int limit, List<string> missing,
        string? lookup = null, int skip = 0)
    {
        var dep = lookup != null || pages.Any(p => p.Framework == "dep");
        var dynamicPages = lookup != null || pages.Any(p => p.Framework == "dyncui");
        var route = layout.Has(Table, "menu_route");
        var args = ParameterColumns.Where(c => dep && layout.Has(Table, c)).ToList();
        var properties = layout.Available(Table, ["id", "menu_code", "menu_name"], missing);
        var byPage = layout.Has(Table, "page_id");
        if (!byPage && ((dep && layout.Has("sm_menu_parameter", "menu_id")) ||
            (dynamicPages && layout.Has("sm_page", "id"))))
            missing.Add($"{Table}.page_id");
        var linked = dep && byPage && properties.Contains("id") &&
            layout.Available("sm_menu_parameter", ["menu_id", "param_id", "param_value"], missing).Length == 3 &&
            layout.Available("sm_page_parameter", ["id", "page_id", "param_code"], missing).Length == 3;
        if (!route)
            missing.Add($"{Table}.menu_route");
        if (!linked && args.Count == 0 && pages.Any(p => p.Framework == "dep"))
            missing.Add($"{Table} (menu parameters)");
        if (route)
            args.Add("menu_route");

        var pageFields = dynamicPages && byPage && layout.Available("sm_page", ["id"], missing).Length != 0
            ? layout.Available("sm_page", ["page_code", "page_route"], missing) : [];
        var join = pageFields.Length > 0 ? "LEFT JOIN dbo.[sm_page] p ON p.[id]=m.[page_id]" : "";
        var fields = properties.Concat(args).Select(c => (Alias: "m", Name: c))
            .Concat(pageFields.Select(c => (Alias: "p", Name: c))).ToList();
        var columns = fields.Select(f => $"LEFT(CONVERT(nvarchar(max),{f.Alias}.[{f.Name}]),4001) AS [{f.Name}]").ToList();
        var matches = new List<string>();
        var parameters = new List<SqlParameter>();
        var keys = new Dictionary<string, string>();
        var forms = Keys("form");
        var queries = Keys("query");
        if (lookup != null)
        {
            matches.AddRange(properties.Where(c => c != "id").Select(c => $"CONVERT(nvarchar(max),m.[{c}])=@menu"));
            if (route)
            {
                const string url = "CONVERT(nvarchar(max),m.[menu_route])";
                matches.Add($"{url}=@menu");
                if (!lookup.Contains('?') && !lookup.Contains('#'))
                    matches.Add($"LEFT({url},PATINDEX(N'%[?#]%',COALESCE({url},N'')+N'?')-1)=@menu");
            }
            parameters.Add(new SqlParameter("@menu", SqlDbType.NVarChar, 4000) { Value = lookup });
        }
        else
        {
            // A digit in a route GUID is not an inline number parameter.
            var inline = args.Select(c => c == "menu_route"
                ? "CASE WHEN m.[menu_route] LIKE N'%=%' OR m.[menu_route] LIKE N'%{%' THEN m.[menu_route] END"
                : $"m.[{c}]");
            Prefilter(forms.Union(queries), inline);
            var paths = fields.Where(f => f.Name is "menu_route" or "menu_code" or "page_code" or "page_route");
            Prefilter(Keys("page"), paths.Select(f => $"{f.Alias}.[{f.Name}]"));
        }
        if (linked && (lookup != null || forms.Length + queries.Length > 0))
        {
            var source = ParameterSource(layout, lookup != null,
                forms.Select(Bind).ToArray(), queries.Select(Bind).ToArray());
            // A parameter join on the outer query would paginate parameters instead of menus.
            // Deduplicate before the bound and keep one extra target to signal overflow.
            columns.Add($"""
                (SELECT DISTINCT TOP ({TargetLimit + 1}) {ParameterCode} AS [param_code],
                    LEFT({ParameterValue},257) COLLATE Latin1_General_100_BIN2 AS [param_value]
                 {source}
                 ORDER BY [param_code], [param_value] FOR JSON PATH) AS [menu_targets]
                """);
            if (lookup == null)
                matches.Add($"EXISTS (SELECT 1 {source})");
        }
        if (matches.Count == 0)
            return null;

        var order = properties.Contains("id") ? "m.[id]" : string.Join(", ", fields.Select(f =>
            $"CONVERT(nvarchar(max),{f.Alias}.[{f.Name}]) COLLATE Latin1_General_100_BIN2"));
        parameters.Add(new SqlParameter("@skip", SqlDbType.Int) { Value = skip });
        parameters.Add(new SqlParameter("@take", SqlDbType.Int) { Value = limit + 1 });
        return new LowCodeCommand($"""
            SELECT {string.Join(", ", columns)}
            FROM dbo.[{Table}] m
            {join}
            WHERE {string.Join(" OR ", matches)}
            ORDER BY {order} OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
            """, parameters.ToArray());

        string[] Keys(string kind) => pages.Where(p => p.Kind == kind).Select(MenuKey)
            .OfType<string>().Where(k => !string.IsNullOrWhiteSpace(k)).Distinct().ToArray();

        string Bind(string key)
        {
            if (!keys.TryGetValue(key, out var name))
            {
                name = $"@k{keys.Count}";
                keys.Add(key, name);
                parameters.Add(new SqlParameter(name, SqlDbType.NVarChar, 4000) { Value = key });
            }
            return name;
        }

        void Prefilter(IEnumerable<string> values, IEnumerable<string> sources)
        {
            var filter = string.Join(" OR ", sources.Select(c => $"CHARINDEX(k.needle,CONVERT(nvarchar(max),{c}))>0"));
            if (filter.Length == 0)
                return;
            var variants = values.SelectMany(key => new[] { key, Uri.EscapeDataString(key) }).Distinct();
            var needles = string.Join(",", variants.Select(key => $"({Bind(key)})"));
            if (needles.Length > 0)
                matches.Add($"EXISTS (SELECT 1 FROM (VALUES {needles}) AS k(needle) WHERE {filter})");
        }
    }

    private static string ParameterSource(Layout layout, bool lookup, string[] forms, string[] queries)
    {
        var filters = new List<string>();
        Include("FormNo", forms);
        Include("QueryNo", queries);
        var scope = layout.Has("sm_page_parameter", "menu_id")
            ? " AND (pp.[menu_id] IS NULL OR pp.[menu_id]=m.[id])" : "";
        return $"""
            FROM dbo.[sm_menu_parameter] mp
            JOIN dbo.[sm_page_parameter] pp ON pp.[id]=mp.[param_id] AND pp.[page_id]=m.[page_id]{scope}
            WHERE mp.[menu_id]=m.[id] AND ({string.Join(" OR ", filters)})
            """;

        void Include(string name, string[] numbers)
        {
            if (lookup)
                filters.Add($"{ParameterCode}=N'{name}'");
            else if (numbers.Length > 0)
                filters.Add($"({ParameterCode}=N'{name}' AND {ParameterValue} IN ({string.Join(",", numbers)}))");
        }
    }

    internal static MenuCandidate Parse(LowCodeRow row, List<string> issues)
    {
        var targets = new HashSet<MenuTarget>();
        var route = row.Get("menu_route");
        var path = route?.Length <= 4000 ? route.Trim().Split('?', '#')[0] : null;
        if (path?.StartsWith('{') == true || path?.Contains('=') == true)
            path = null; // Do not echo parameter-only routes.
        foreach (var pair in row.Where(p => p.Key != "menu_targets" && p.Value?.Length > 4000))
            issues.Add($"{Table}.{pair.Key} clipped");

        var page = DynamicTarget(row, path, issues);
        if (page != null)
            Add(page);

        if (row.Get("menu_targets") is { } json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    throw new JsonException();
                if (doc.RootElement.GetArrayLength() > TargetLimit)
                    issues.Add("Menu parameter target limit reached");
                foreach (var item in doc.RootElement.EnumerateArray().Take(TargetLimit))
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("param_code", out var code) ||
                        code.ValueKind != JsonValueKind.String)
                        throw new JsonException();
                    var number = item.TryGetProperty("param_value", out var value) &&
                        value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : "";
                    // SQL returns a 257th character as a sentinel. Never trim a clipped prefix into a valid key.
                    if (number.Length > 256)
                        issues.Add("Menu parameter value clipped");
                    else
                        Parameter(code.GetString()!, number);
                }
            }
            catch (JsonException)
            {
                issues.Add("Invalid menu parameter projection");
            }
        }

        foreach (var column in ParameterColumns.Append("menu_route"))
        {
            var raw = row.Get(column);
            if (string.IsNullOrWhiteSpace(raw) || raw.Length > 4000)
                continue;
            raw = raw.Trim();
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
            if (string.IsNullOrWhiteSpace(target.Key) || target.Key.Length > 256 || target.Key.Any(char.IsControl) ||
                (target.Kind == "page" && string.IsNullOrWhiteSpace(target.AppCode)) ||
                target.AppCode is { Length: > 256 } || target.AppCode?.Any(char.IsControl) == true)
                issues.Add($"Invalid {target.MatchedBy} target");
            else
                targets.Add(target);
        }
    }

    private static MenuTarget? DynamicTarget(LowCodeRow row, string? path, List<string> issues)
    {
        if (path != null && (path.StartsWith("DyncUI/", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/DyncUI/", StringComparison.OrdinalIgnoreCase)))
        {
            var parts = path.TrimEnd('/').Split('/');
            if (parts.Length < 4 || !parts[^4].Equals("DyncUI", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(parts[^3]))
            {
                issues.Add("Unrecognized DyncUI route");
                return null;
            }
            var name = Uri.UnescapeDataString(parts[^1]);
            const string marker = "_uuid_";
            var suffix = name.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (suffix >= 0 && name.Length == suffix + marker.Length + 36 &&
                Guid.TryParseExact(name.AsSpan(suffix + marker.Length), "D", out _))
                name = name[..suffix];
            return new("page", name, Uri.UnescapeDataString(parts[^2]));
        }

        // A bare APP-Page route or menu title is not a DyncUI discriminator.
        MenuTarget? target = null;
        if (row.Get("menu_code")?.Split('.') is [var prefix, var app, var namePart, var first, var second] &&
            prefix.Equals("DyncUI", StringComparison.OrdinalIgnoreCase) &&
            first.Length > 0 && first.All(char.IsAsciiDigit) && second.Length > 0 && second.All(char.IsAsciiDigit))
            target = new("page", namePart, app) { MatchedBy = "menu_code" };

        var code = row.Get("page_code");
        if (code?.StartsWith("dync-", StringComparison.OrdinalIgnoreCase) != true)
            return target;
        var key = code[5..];
        var route = row.Get("page_route");
        if (string.IsNullOrEmpty(route) || key.Equals(route, StringComparison.OrdinalIgnoreCase))
        {
            if (target != null && key.Equals($"{target.AppCode}-{target.Key}", StringComparison.OrdinalIgnoreCase))
                return target;
            if (target == null && key.Split('-') is [var application, var page])
                return new("page", page, application) { MatchedBy = "page_code" };
        }
        issues.Add("Ambiguous DyncUI page code or route");
        return null;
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
