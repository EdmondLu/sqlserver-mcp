using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;

namespace SqlServerMcp.Extensions.LowCode;

internal static class DepAdapter
{
    internal const string Form = "pb_web_form";
    internal const string Field = "pb_web_form_field";
    internal const string Tool = "pb_web_form_tool";
    internal const string Query = "pb_web_query";
    internal const string Item = "pb_web_query_item";
    internal const string ItemField = "pb_web_query_item_field";
    internal const string Filter = "pb_query_control_field";
    internal const string Bill = "pbBillType";

    internal static readonly PageType[] Types =
    [
        new("dep", "form", Form, ["no", "name"], ["usable", "version_number"],
        [
            new(Form, ["list_sql", "list_count_sql", "main_sql", "main_init_sql", "main_details_sql",
                "before_edit_sql", "before_save_sql", "after_save_sql", "before_delete_sql", "after_delete_sql",
                "before_send_to_audit_sql", "after_send_to_audit_sql", "before_un_send_to_audit_sql",
                "after_un_send_to_audit_sql", "before_audit_sql", "after_audit_sql", "before_un_audit_sql",
                "after_un_audit_sql", "update_default_value_sql", "print_after_sql", "tree_index_sql",
                "file_add_sql", "file_delete_sql", "report_format_sql"], []),
            new(Bill, ["sAuditFinishEvent"], [], "sBillTypeNo", Indirect: true),
            new("pb_web_form_dtl", ["sql", "init_sql", "before_delete_sql", "pivot_column_sql",
                "update_default_value_sql"], ["usable"]),
            new("pb_web_form_details", ["sql", "dynamic_column_sql"], ["usable"]),
            new(Tool, ["sql", "init_sql"], ["usable"]),
            new("pb_web_form_tool_task", ["sql"], []),
            new("pb_web_form_import", ["sql", "count_sql", "after_import_sql"], ["usable"]),
            new(Field, ["field_name", "field_caption", "control_sql", "control_count_sql",
                "control_rang_sql", "before_control_sql_execute", "formula_sql"], ["field_name", "table_id", "usable"]),
            new(Filter, ["field_name", "field_caption", "field_attach_sql", "query_extend_sql", "control_sql"],
                ["field_name", "control_type", "usable"])
        ]),
        new("dep", "query", Query, ["query_no", "query_name"], ["usable", "version_number"],
        [
            new(Item, ["sql_script", "count_sql_script"], ["usable"]),
            new(ItemField, ["field_name", "field_caption"], ["field_name", "usable"])
        ])
    ];

    // Keep the shared trace and text-search descriptors unchanged. Each list is
    // a bounded snippet of its own, never a label repeated on every field hit.
    internal static Source InspectionSource(Source source, Layout layout)
    {
        if (source.Table == Tool && !layout.Has(Tool, "usable"))
            return source with { Labels = [] };
        if (source.Table != Field)
            return source;

        var links = new[] { "control_related_field_list", "control_auto_fill_field_list" }
            .Where(c => layout.Has(Field, c)).ToArray();
        if (links.Length == 0)
            return source;

        // Spend the row budget on SQL and links before plain names and captions.
        var columns = source.Columns.Concat(links).OrderBy(c => c is "field_name" or "field_caption");
        return source with { Columns = columns.ToArray() };
    }

    // The finish event can be the only script on an otherwise empty form.
    // Parse the whole bounded value, not just the excerpt sent to the client.
    internal static ApprovalAnalysis InspectApproval(string script, bool clipped)
    {
        if (clipped)
            return new("clipped", []);
        var parser = new TSql180Parser(true);
        var slots = new HashSet<int>();
        var sql = NormalizeSlots(parser, script, slots);
        var tree = parser.Parse(new StringReader(sql), out var errors);
        if (errors.Count > 0)
            return new("unparsed", []);
        return ApprovalVisitor.Analyze(tree, slots);
    }

    // DEP fills :[name] at runtime. Parse a copy with variable tokens instead.
    // Strings and comments stay intact. This text is never sent to SQL Server.
    private static string NormalizeSlots(TSqlParser parser, string script, HashSet<int> slots)
    {
        if (!script.Contains(":[", StringComparison.Ordinal)) return script;
        var tokens = parser.GetTokenStream(new StringReader(script), out var errors);
        if (errors.Count != 0) return script;
        var output = new StringBuilder();
        var start = 0;
        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            var colon = tokens[i];
            if (colon.TokenType != TSqlTokenType.Colon || (colon.Offset > 0 && script[colon.Offset - 1] == ':'))
                continue;
            var key = tokens[i + 1];
            if (key.Offset != colon.Offset + 1 || key.Text is not { Length: > 2 } text ||
                text[0] != '[' || text[^1] != ']' || !V4Config.SimpleIdentifier(text[1..^1]))
                continue;
            output.Append(script, start, colon.Offset - start);
            slots.Add(output.Length);
            output.Append("@dep_").Append(i);
            start = key.Offset + text.Length;
        }
        return start == 0 ? script : output.Append(script, start, script.Length - start).ToString();
    }

    public static SourceJoin? Join(PageType type, Source source, Layout layout, List<string> missing)
    {
        var table = source.Table;
        switch (table)
        {
            case Bill:
                // Never guess the bill type from a form number, name or business table suffix.
                foreach (var (left, right) in new[] { ("bill_type_no", "sBillTypeNo"), ("bill_type", "sBillTypeNo"),
                             ("bill_type_guid", "uGUID"), ("bill_type_id", "iIden") })
                {
                    if (layout.Has(Form, left) && layout.Has(Bill, right))
                        return new SourceJoin($"JOIN dbo.[{Bill}] s ON CONVERT(nvarchar(max),p.[{left}]) COLLATE DATABASE_DEFAULT = " +
                            $"CONVERT(nvarchar(max),s.[{right}]) AND NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(max),p.[{left}]))),N'') IS NOT NULL",
                            $"{Form}.{left} -> {Bill}.{right}");
                }
                return ApprovalViaMenu(layout, missing);

            case Filter:
                if (layout.Available(table, ["source_id", "source_type"], missing).Length != 2)
                    return null;
                return new SourceJoin($"JOIN dbo.[{Filter}] s ON s.[source_type]=N'WebForm' " +
                    "AND s.[source_id]=CONVERT(nvarchar(50),p.[id])", $"{Form}.id -> {Filter}.source_id (WebForm)");

            case ItemField:
                var itemKey = layout.First(table, "query_item_id", "item_id");
                if (itemKey != null && layout.Has(Item, "id") && layout.Has(Item, "query_id"))
                {
                    var hasUsable = layout.Available(Item, ["usable"], missing).Length > 0;
                    return new SourceJoin($"JOIN dbo.[{Item}] i ON i.[query_id]=p.[id] " +
                        $"JOIN dbo.[{table}] s ON s.[{itemKey}]=i.[id]",
                        $"{Query}.id -> {Item}.query_id, {Item}.id -> {table}.{itemKey}",
                        HasItem: true, HasItemUsable: hasUsable);
                }
                if (!layout.Has(table, "query_id"))
                {
                    missing.Add($"{table}.query_item_id -> {Item}.id, {Item}.query_id or {table}.query_id");
                    return null;
                }
                missing.Add($"{ItemField} -> {Item} (item status unavailable)");
                break;
        }

        var foreignKey = type.Table == Form ? "form_id" : "query_id";
        if (layout.Available(table, [foreignKey], missing).Length == 0)
            return null;
        return new SourceJoin($"JOIN dbo.[{table}] s ON s.[{foreignKey}]=p.[id]",
            $"{type.Table}.id -> {table}.{foreignKey}");
    }

    private static SourceJoin? ApprovalViaMenu(Layout layout, List<string> missing)
    {
        // Shared business tables are not unique identifiers. Only pair a page's
        // FormNo with the BillTypeNo declared by the very same menu.
        if (!layout.Has(Form, "no") || !layout.Has(Bill, "sBillTypeNo") ||
            layout.Available(LowCodeSql.Menu, ["id", "page_id"], missing).Length != 2 ||
            layout.Available("sm_menu_parameter", ["menu_id", "param_id", "param_value"], missing).Length != 3 ||
            layout.Available("sm_page_parameter", ["id", "page_id", "param_code"], missing).Length != 3 ||
            layout.Available("sm_page_default_parameter", ["id", "param_code"], missing).Length != 2)
        {
            missing.Add($"{Form} -> {Bill} (bill type key or menu parameters)");
            return null;
        }

        var scope = layout.Has("sm_page_parameter", "menu_id")
            ? "AND (fp.[menu_id] IS NULL OR fp.[menu_id]=bm.[id])" : "";
        return new SourceJoin($"""
            JOIN dbo.[sm_menu] bm ON EXISTS (
                SELECT 1 FROM dbo.[sm_menu_parameter] fm
                JOIN dbo.[sm_page_parameter] fp ON fp.[id]=fm.[param_id] AND fp.[page_id]=bm.[page_id] {scope}
                WHERE fm.[menu_id]=bm.[id] AND fp.[param_code]=N'FormNo'
                  AND fm.[param_value] COLLATE DATABASE_DEFAULT=CONVERT(nvarchar(max),p.[no])
                  AND NULLIF(LTRIM(RTRIM(fm.[param_value])),N'') IS NOT NULL)
            JOIN dbo.[{Bill}] s ON EXISTS (
                SELECT 1 FROM dbo.[sm_menu_parameter] mb
                JOIN dbo.[sm_page_default_parameter] dp ON dp.[id]=mb.[param_id]
                WHERE mb.[menu_id]=bm.[id] AND dp.[param_code]=N'BillTypeNo'
                  AND mb.[param_value] COLLATE DATABASE_DEFAULT=s.[sBillTypeNo]
                  AND NULLIF(LTRIM(RTRIM(mb.[param_value])),N'') IS NOT NULL)
            """, $"{Form}.no -> sm_menu_parameter.FormNo -> sm_menu.id -> sm_menu_parameter.BillTypeNo -> {Bill}.sBillTypeNo",
            ViaMenu: true);
    }
}

internal sealed record ProcedureCall(string Name, int Line);
internal sealed record ApprovalAnalysis(string Status, ProcedureCall[] StaticCalls, bool TemplateParameters = false)
{
    public ApprovalMappings Mappings { get; init; } = new([], [], [], false);
}
