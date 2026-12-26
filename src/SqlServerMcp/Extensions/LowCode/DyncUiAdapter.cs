using System.Text.Json;

namespace SqlServerMcp.Extensions.LowCode;

internal static class DyncUiAdapter
{
    internal const string Page = "pbWebDyncUI";
    internal const string Chart = "pbWebChartConfig";
    internal const string Code = "pbWebDyncCode";
    internal const string Event = "pbWebDyncUISql";

    internal static readonly PageType[] Types =
    [
        new("dyncui", "page", Page, ["page_name", "app_code"], ["usable"],
        [
            new(Page, ["json_config"], []),
            new(Chart, ["json_config"], ["control_name", "version"]),
            new(Code, ["script", "name"], ["name"]),
            new(Event, ["sql_text", "sql_name", "sql_event"], ["sql_name", "sql_event", "usable"])
        ])
    ];

    public static SourceJoin? Join(Source source, Layout layout, List<string> missing)
    {
        var table = source.Table;
        if (layout.Has(table, "dync_ui_id"))
            return new SourceJoin($"JOIN dbo.[{table}] s ON s.[dync_ui_id]=p.[id]", $"{Page}.id -> {table}.dync_ui_id");

        // A page name alone is not unique across applications.
        if (layout.Has(Page, "app_code") && layout.Has(Page, "page_name") &&
            layout.Has(table, "app_code") && layout.Has(table, "page_name"))
        {
            return new SourceJoin($"JOIN dbo.[{table}] s ON s.[app_code]=p.[app_code] AND s.[page_name]=p.[page_name]",
                $"{Page} -> {table} (app_code, page_name)");
        }
        missing.Add($"{table}.dync_ui_id or (app_code, page_name)");
        return null;
    }

    // Only connect a simple binding to an unambiguous script on this page.
    // Expressions and overloaded names remain as supplied by the control.
    internal static void LinkBindings(LowCodePage page)
    {
        var scripts = page.Evidence.Where(e => e.Table == Code && e.Column == "script" &&
                e.SourceId != null && e.Labels.ContainsKey("name"))
            .GroupBy(e => e.Labels["name"].Split('(', 2)[0].Trim(), StringComparer.Ordinal)
            .Where(group => group.Key.Length > 0 && group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().SourceId, StringComparer.Ordinal);

        foreach (var evidence in page.Evidence)
        foreach (var binding in evidence.Bindings ?? [])
            if (binding.Value.ValueKind == JsonValueKind.String &&
                scripts.TryGetValue(binding.Value.GetString()!, out var id))
                binding.MatchingScriptId = id;
    }

    // Return the original binding, never evaluate JavaScript or merge the design
    // copy with the runtime control. A method string is not a boolean.
    internal static Binding[] ParseBindings(string json, string? control, int limit, out bool truncated)
    {
        using var doc = JsonDocument.Parse(json);
        var found = new List<Binding>();
        Visit(doc.RootElement, "$", control);
        truncated = found.Count > limit;
        return found.Take(limit).ToArray();

        void Visit(JsonElement element, string path, string? owner)
        {
            if (found.Count > limit)
                return;
            if (element.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var child in element.EnumerateArray())
                {
                    Visit(child, $"{path}[{index++}]", owner);
                    if (found.Count > limit)
                        break;
                }
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                owner = Value("control_name") ?? owner;
                var field = Value("field") ?? Value("prop") ?? Value("field_name") ?? Value("fieldName")
                    ?? Value("dataIndex") ?? Value("key");
                foreach (var property in element.EnumerateObject())
                {
                    if (found.Count > limit)
                        break;
                    if (property.Name is "isHide" or "disabled" or "isDisabled" or "hidden" or "readOnly"
                        && property.Value.ValueKind is JsonValueKind.String or JsonValueKind.True or JsonValueKind.False)
                    {
                        found.Add(new Binding(path, owner, field, property.Name, property.Value.Clone()));
                    }
                    else if (property.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                        Visit(property.Value, $"{path}.{property.Name}", owner);
                }
            }

            string? Value(string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        }
    }
}

internal sealed record Binding(string Path, string? Control, string? Field, string Property, JsonElement Value)
{
    public string? MatchingScriptId { get; set; }
}
