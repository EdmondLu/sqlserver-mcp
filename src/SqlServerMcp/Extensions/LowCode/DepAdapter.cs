using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Extensions.LowCode;

internal static class DepAdapter
{
    internal const string Form = "pb_web_form";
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
            new("pb_web_form_tool", ["sql", "init_sql"], ["usable"]),
            new("pb_web_form_tool_task", ["sql"], []),
            new("pb_web_form_import", ["sql", "count_sql", "after_import_sql"], ["usable"]),
            new("pb_web_form_field", ["field_name", "field_caption", "control_sql", "control_count_sql",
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

    // The finish event can be the only script on an otherwise empty form.
    // Parse the whole bounded value, not just the excerpt sent to the client.
    internal static ApprovalAnalysis InspectApproval(string script, bool clipped)
    {
        if (clipped)
            return new("clipped", []);
        var tree = new TSql180Parser(true).Parse(new StringReader(script), out var errors);
        if (errors.Count > 0)
            return new("unparsed", []);
        var visitor = new ApprovalVisitor();
        tree.Accept(visitor);
        return new(visitor.Calls.Count > 50 ? "calls_clipped" : "parsed", visitor.Calls.Take(50).ToArray());
    }

    private sealed class ApprovalVisitor : TSqlFragmentVisitor
    {
        public List<ProcedureCall> Calls { get; } = [];

        public override void Visit(ExecutableProcedureReference node)
        {
            if (node.ProcedureReference?.ProcedureReference?.Name is { } name)
                Calls.Add(new(string.Join(".", name.Identifiers.Select(id => id.Value)), node.StartLine));
        }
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
                        return new SourceJoin($"JOIN dbo.[{Bill}] s ON CONVERT(nvarchar(max),p.[{left}]) = " +
                            $"CONVERT(nvarchar(max),s.[{right}]) AND NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(max),p.[{left}]))),N'') IS NOT NULL",
                            $"{Form}.{left} -> {Bill}.{right}");
                }
                missing.Add($"{Form} -> {Bill} (bill type key)");
                return null;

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
}

internal sealed record ProcedureCall(string Name, int Line);
internal sealed record ApprovalAnalysis(string Status, ProcedureCall[] StaticCalls);
