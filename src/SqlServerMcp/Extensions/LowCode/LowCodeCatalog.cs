using SqlServerMcp.Configuration;

namespace SqlServerMcp.Extensions.LowCode;

public static class LowCodeCatalog
{
    public static TextSearchOptions Build(IReadOnlyCollection<string> extensions)
    {
        var targets = new List<TextSearchTargetOptions>();
        foreach (var page in Frameworks.Enabled(extensions))
        foreach (var source in page.Sources)
        foreach (var column in source.Columns)
        {
            var (name, labels) = Metadata(source.Table);
            if (name == column || labels.Contains(column))
                continue;

            targets.Add(new TextSearchTargetOptions
            {
                Profile = page.Framework,
                Schema = "dbo",
                Table = source.Table,
                KeyColumn = source.Key,
                NameColumn = name,
                LabelColumns = [.. labels],
                TextColumn = column,
                ContentKind = column switch
                {
                    "script" => "javascript",
                    "json_config" => "json",
                    "field_name" or "field_caption" => "text",
                    _ => "sql"
                }
            });
        }
        return new TextSearchOptions { Targets = [.. targets] };
    }

    private static (string? Name, string[] Labels) Metadata(string table) => table switch
    {
        DepAdapter.Form => ("name", ["no"]),
        DepAdapter.Item => (null, ["query_id"]),
        DepAdapter.ItemField => ("field_caption", []),
        DepAdapter.Filter => ("field_caption", ["source_id", "source_type"]),
        DepAdapter.Bill => (null, []),
        DyncUiAdapter.Page => ("page_name", ["app_code"]),
        DyncUiAdapter.Chart => ("control_name", []),
        DyncUiAdapter.Code => ("name", ["page_name", "app_code"]),
        DyncUiAdapter.Event => ("sql_name", ["sql_event", "dync_ui_id"]),
        _ => (null, ["form_id"])
    };
}
