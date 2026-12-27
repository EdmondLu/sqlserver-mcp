using System.Text.Json;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Extensions.LowCode;

internal static class DyncUiAdapter
{
    internal const string Page = "pbWebDyncUI";
    internal const string Chart = "pbWebChartConfig";
    internal const string Code = "pbWebDyncCode";
    internal const string Event = "pbWebDyncUISql";
    internal const int BindingLimit = 100;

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

    internal static HashSet<string>? BindingFields(string[]? fields)
    {
        if (fields == null)
            return null;
        if (fields.Length is 0 or > 32 ||
            fields.Any(f => string.IsNullOrWhiteSpace(f) || f.Length > 256 || f.Any(char.IsControl)))
            throw new SqlMcpException(ErrorCodes.ConfigInvalid,
                "Supply 1-32 non-empty fields of at most 256 characters each, without control characters.");
        return new HashSet<string>(fields, StringComparer.Ordinal);
    }

    // Check uniqueness before eligibility. A disabled duplicate is still ambiguous.
    // Older layouts without usable can only provide a static name match.
    internal static void LinkBindings(LowCodePage page, bool hasUsable = false)
    {
        var scripts = page.Evidence.Where(e => e.Table == Code && e.Column == "script" &&
                e.Labels.ContainsKey("name"))
            .GroupBy(e => e.Labels["name"].Split('(', 2)[0].Trim(), StringComparer.Ordinal)
            .Where(group => group.Key.Length > 0 && group.Count() == 1)
            .Where(group => CanLink(group.Single()))
            .ToDictionary(group => group.Key, group => group.Single().SourceId, StringComparer.Ordinal);

        foreach (var evidence in page.Evidence)
        foreach (var binding in evidence.Bindings ?? [])
            if (binding.Value.ValueKind == JsonValueKind.String && binding.Property is not ("control" or "controlName") &&
                scripts.TryGetValue(binding.Value.GetString()!, out var id))
                binding.MatchingScriptId = id;

        bool CanLink(LowCodeEvidence script)
        {
            if (string.IsNullOrWhiteSpace(script.SourceId))
                return false;
            if (!script.Labels.TryGetValue("usable", out var value))
                return !hasUsable;
            return value.Trim() == "1" || (bool.TryParse(value, out var enabled) && enabled);
        }
    }

    // A grid column can point to a separate editor. Index each copy independently
    // and only follow a one-to-one control_name in that copy of this page.
    internal sealed class ControlIndex
    {
        private readonly Dictionary<string, string?> _columns = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _controls = new(StringComparer.Ordinal);

        public void Add(string? name, JsonElement config)
        {
            if (!string.IsNullOrWhiteSpace(name))
                _controls[name] = _controls.GetValueOrDefault(name) + 1;
            if (config.ValueKind != JsonValueKind.Object ||
                !config.TryGetProperty("columnsConfig", out var columns) || columns.ValueKind != JsonValueKind.Array)
                return;
            foreach (var column in columns.EnumerateArray())
            {
                var id = Text(column, "control_name");
                if (!string.IsNullOrWhiteSpace(id) && !_columns.TryAdd(id, Text(column, "prop")))
                    _columns[id] = null;
            }
        }

        public string? Find(string? name) => name != null && _controls.GetValueOrDefault(name) == 1
            ? _columns.GetValueOrDefault(name) : null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static ControlIndex? IndexCharts(IEnumerable<LowCodeRow> rows)
    {
        var index = new ControlIndex();
        foreach (var row in rows)
        {
            var json = row.Get("snippet") ?? "";
            if (!int.TryParse(row.Get("textUnits"), out var size) || size != json.Length)
                return null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                index.Add(row.Get("s_control_name"), doc.RootElement);
            }
            catch (JsonException) { return null; } // The evidence pass reports this row.
        }
        return index;
    }

    // Return the original binding, never evaluate JavaScript or merge the design
    // copy with the runtime control. A method string is not a boolean.
    internal static Binding[]? ParseBindings(string json, string? control, int limit, out bool truncated,
        IReadOnlySet<string>? fields = null, ControlIndex? charts = null)
    {
        using var doc = JsonDocument.Parse(json);
        if (fields != null && doc.RootElement.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
        {
            truncated = false;
            return null;
        }
        ControlIndex? design = null;
        if (fields != null && control == null && doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            design = new ControlIndex();
            foreach (var item in doc.RootElement.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("json_config", out var config))
                    design.Add(Text(item, "control_name"), config);
        }
        var found = new List<Binding>();
        Visit(doc.RootElement, "$", control, charts?.Find(control));
        truncated = found.Count > limit;
        return found.Take(limit).ToArray();

        void Visit(JsonElement element, string path, string? owner, string? inlineField = null, bool component = false)
        {
            if (found.Count > limit)
                return;
            if (element.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var child in element.EnumerateArray())
                {
                    if (child.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        Visit(child, $"{path}[{index}]", owner, component: path == "$" && design != null);
                    index++;
                    if (found.Count > limit)
                        break;
                }
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                var name = Text(element, "control_name");
                if (name != null && name != owner)
                    inlineField = null;
                owner = name ?? owner;
                var field = Text(element, "field") ?? Text(element, "prop") ?? Text(element, "field_name") ??
                    Text(element, "fieldName") ?? Text(element, "dataIndex") ?? Text(element, "key") ?? inlineField;
                var matches = fields == null || (field != null && fields.Contains(field));
                foreach (var property in element.EnumerateObject())
                {
                    if (found.Count > limit)
                        break;
                    if (property.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                    {
                        var inline = fields != null && property.Name is "control" or "editor";
                        var editor = component && property.Name == "json_config" ? design?.Find(name) : null;
                        Visit(property.Value, $"{path}.{property.Name}", owner, inline ? field : editor);
                    }
                    else if (matches && IsBinding(property))
                        found.Add(new Binding(path, owner, field, property.Name, property.Value.Clone()));
                }
            }
        }

        bool IsBinding(JsonProperty property) => property.Name switch
        {
            "isHide" or "disabled" or "isDisabled" or "hidden" or "readOnly" =>
                property.Value.ValueKind is JsonValueKind.String or JsonValueKind.True or JsonValueKind.False,
            // Keep the default budget for visibility/editability. References and
            // change handlers are supplemental evidence only for requested fields.
            "_$hs_change" or "control" or "controlName" => fields != null && property.Value.ValueKind == JsonValueKind.String,
            _ => false
        };
    }
}

internal sealed record Binding(string Path, string? Control, string? Field, string Property, JsonElement Value)
{
    public string? MatchingScriptId { get; set; }
}
