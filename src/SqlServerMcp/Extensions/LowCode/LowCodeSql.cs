using System.Data;
using Microsoft.Data.SqlClient;

namespace SqlServerMcp.Extensions.LowCode;

internal sealed record LowCodeCommand(string Sql, SqlParameter[] Parameters);
internal sealed record Via(string Schema, string Name, string Target);

internal sealed class LowCodeRow : Dictionary<string, string?>
{
    public string? Get(string column) => TryGetValue(column, out var value) ? value : null;

    public Dictionary<string, string> Labels(string prefix) => this
        .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal) && pair.Value != null)
        .ToDictionary(pair => pair.Key[prefix.Length..], pair => pair.Value!);
}

internal static class LowCodeSql
{
    internal const string Menu = "sm_menu";
    internal const int ModuleLimit = 12;

    private static SqlParameter Number(string name, int value) => new(name, SqlDbType.Int) { Value = value };
    internal static SqlParameter Text(string name, string value) => new(name, SqlDbType.NVarChar, 512) { Value = value };

    internal static LowCodeCommand Metadata(PageType[] types)
    {
        var tables = types.SelectMany(type => type.Tables)
            .Concat([Menu, "sm_menu_parameter", "sm_page_parameter", "sm_page"])
            .Concat(types.Any(t => t.Table == DepAdapter.Form) ? ["sm_page_default_parameter"] : Array.Empty<string>())
            .Distinct()
            .Select((table, index) => Text($"@t{index}", table)).ToArray();
        return new($"""
            SELECT t.name AS tableName, c.name AS columnName
            FROM sys.tables AS t
            JOIN sys.columns AS c ON c.object_id=t.object_id
            WHERE t.schema_id=SCHEMA_ID(N'dbo') AND t.name IN ({string.Join(", ", tables.Select(p => p.ParameterName))});
            """, tables);
    }

    // One visible, resolved, same-database dependency edge only. A subsequent
    // text hit on the referencing module is evidence to check, not execution.
    // Several targets can match a column name. Spend one slot per module
    // and keep the first matching edge as a deterministic example.
    internal static LowCodeCommand Dependencies(string keyword) => new("""
        SELECT TOP (@take) s.name AS schemaName, m.name AS moduleName,
            MIN(CONCAT(OBJECT_SCHEMA_NAME(t.object_id), N'.', t.name, CASE WHEN c.name=@key THEN N'.'+c.name END)) AS targetName
        FROM sys.sql_expression_dependencies d
        JOIN sys.objects m ON m.object_id=d.referencing_id
        JOIN sys.schemas s ON s.schema_id=m.schema_id
        JOIN sys.objects t ON t.object_id=d.referenced_id
        LEFT JOIN sys.columns c ON c.object_id=t.object_id AND c.column_id=d.referenced_minor_id
        WHERE d.referenced_class=1 AND d.referencing_class=1
          AND d.referenced_server_name IS NULL AND d.referenced_database_name IS NULL
          AND m.type IN (N'P',N'V',N'FN',N'IF',N'TF') AND m.is_ms_shipped=0
          AND (t.name=@key OR CONCAT(OBJECT_SCHEMA_NAME(t.object_id), N'.', t.name)=@key OR c.name=@key)
        GROUP BY s.name, m.name
        ORDER BY schemaName, moduleName;
        """, [Number("@take", ModuleLimit + 1), Text("@key", keyword)]);

    internal static LowCodeCommand? Locate(PageType type, PageSelection selection, Layout layout,
        List<string> missing, int limit, MenuTarget? target = null)
    {
        if (!HasIdentity(type, layout, missing))
            return null;
        var columns = PageColumns(type, layout, missing);
        if (type.Table == DepAdapter.Form && layout.Has(type.Table, "update_time"))
            columns += ", CONVERT(nvarchar(48),p.[update_time],126) AS [p_update_time]";
        var predicates = new List<string> { "CONVERT(nvarchar(max),p.[id])=@key" };
        var parameters = new List<SqlParameter> { Number("@take", limit + 1), Text("@key", target?.Key ?? selection.Key!) };
        if (target != null)
        {
            // Menu numbers are not page IDs or titles. DyncUI names are app-scoped.
            if (!layout.Has(type.Table, target.Column) || (target.AppCode != null && !layout.Has(type.Table, "app_code")))
                return null;
            var match = $"CONVERT(nvarchar(max),p.[{target.Column}])=@key";
            if (target.AppCode != null)
            {
                match += " AND p.[app_code]=@app";
                parameters.Add(Text("@app", target.AppCode));
            }
            predicates = [match];
        }
        else if (!selection.ById)
        {
            foreach (var name in type.Selectors.Where(c => c != "app_code" && layout.Has(type.Table, c)))
                predicates.Add($"CONVERT(nvarchar(max),p.[{name}])=@key");
            if (type.Table == DyncUiAdapter.Page)
            {
                if (layout.Has(type.Table, "app_code") && layout.Has(type.Table, "page_name"))
                    predicates.Add("CONCAT(p.[app_code],N'.',p.[page_name])=@key");
                foreach (var number in new[] { "page_id", "iden", "page_no" }.Where(n => layout.Has(type.Table, n)))
                    predicates.Add($"CONVERT(nvarchar(max),p.[{number}])=@key");
            }
        }

        return new($"""
            SELECT TOP (@take) {columns}
            FROM dbo.[{type.Table}] p
            WHERE {string.Join(" OR ", predicates)}
            ORDER BY p.[id];
            """, parameters.ToArray());
    }

    internal static LowCodeCommand? Evidence(PageType type, Source source, Layout layout,
        List<string> missing, string? pageId, string? keyword, IReadOnlyList<Via> modules,
        int limit, int readLength, out string? path)
    {
        path = null;
        var inspectForm = keyword == null && pageId != null && type.Table == DepAdapter.Form;
        var table = source.Table;
        var available = layout.Available(table, source.Columns, missing);
        if (!HasIdentity(type, layout, missing) || available.Length == 0)
            return null;

        var root = table == type.Table;
        var join = root ? new SourceJoin("", table) : type.Framework == "dep"
            ? DepAdapter.Join(type, source, layout, missing)
            : DyncUiAdapter.Join(source, layout, missing);
        if (join == null)
            return null;

        path = join.Path;
        var alias = root ? "p" : "s";
        var pageColumns = PageColumns(type, layout, missing);
        var context = layout.Available(table, source.Labels, missing)
            .Select(c => $"CONVERT(nvarchar(256),{alias}.[{c}]) AS [s_{c}]").ToList();
        if (inspectForm && table is DepAdapter.Field or DepAdapter.Tool)
        {
            if (layout.Has(table, "update_time"))
                context.Add("CONVERT(nvarchar(48),s.[update_time],126) AS [s_update_time]");
            if (table == DepAdapter.Tool && layout.Has(table, "name"))
            {
                context.Add("CONVERT(nvarchar(256),s.[name]) AS [s_name]");
                context.Add("CASE WHEN DATALENGTH(CONVERT(nvarchar(max),s.[name]))>512 THEN N'true' END AS [s_name_truncated]");
            }
        }
        if (table == DepAdapter.Bill)
        {
            foreach (var col in new[] { "sRelatedTableName", "sRelatedFieldName", "bUsable", "iVersion" })
                if (layout.Has(table, col))
                    context.Add($"CONVERT(nvarchar(256),s.[{col}]) AS [s_{col}]");
            if (join.ViaMenu)
            {
                context.Add("CONVERT(nvarchar(256),bm.[id]) AS s_menuId");
                if (layout.Has(Menu, "menu_code")) context.Add("bm.[menu_code] AS s_menuCode");
                if (layout.Has(Menu, "usable")) context.Add("bm.[usable] AS s_menuUsable");
            }
        }
        if (join.HasItemUsable)
            context.Add("CONVERT(nvarchar(32),i.[usable]) AS [s_item_usable]");
        if (join.HasItem)
            context.Add("CONVERT(nvarchar(256),i.[id]) AS [s_item_id]");
        var key = layout.Available(table, [source.Key], missing).Length > 0
            ? $"CONVERT(nvarchar(256),{alias}.[{source.Key}])" : "CONVERT(nvarchar(256),NULL)";
        var values = available.Select((c, i) =>
            $"({i},N'{c}',CONVERT(nvarchar(max),{alias}.[{c}]) COLLATE DATABASE_DEFAULT)");
        var parameters = new List<SqlParameter> { Number("@take", limit + 1), Number("@width", readLength) };
        var search = "";
        string predicate, position, start, priority, termIndex;
        if (keyword == null)
        {
            parameters.Add(Text("@id", pageId!));
            predicate = "CONVERT(nvarchar(max),p.[id])=@id";
            position = "NULL";
            start = "1";
            priority = "v.seq, sourceId";
            termIndex = "NULL";
        }
        else
        {
            var terms = new List<string> { "(0,@keyword)" };
            parameters.Add(Text("@keyword", keyword));
            for (var i = 0; i < modules.Count; i++)
            {
                parameters.Add(Text($"@m{i}", modules[i].Name));
                terms.Add($"({i + 1},@m{i})");
            }
            search = $"""
                CROSS JOIN (VALUES {string.Join(",", terms)}) AS n(termIndex,needle)
                CROSS APPLY (VALUES (CHARINDEX(n.needle,v.body))) AS hit(pos)
                """;
            predicate = "hit.pos>0";
            position = "hit.pos";
            start = "CASE WHEN hit.pos>@width/3 THEN hit.pos-@width/3 ELSE 1 END";
            // One matching row per page before a second row on any page.
            priority = $"ROW_NUMBER() OVER (PARTITION BY p.[id] ORDER BY n.termIndex,v.seq,{key}), p.[id]";
            termIndex = "n.termIndex";
        }

        return new($"""
            SELECT TOP (@take) {pageColumns}, {key} AS sourceId,
                {(context.Count == 0 ? "" : string.Join(", ", context) + ",")}
                v.col AS sourceColumn, {position} AS matchStart, {termIndex} AS termIndex,
                {start} AS snippetStart, SUBSTRING(v.body,{start},@width) AS snippet,
                DATALENGTH(v.body)/2 AS textUnits
            FROM dbo.[{type.Table}] p
            {join.Sql}
            CROSS APPLY (VALUES {string.Join(",\n", values)}) AS v(seq,col,body)
            {search}
            WHERE {predicate} AND DATALENGTH(v.body)>0
            ORDER BY {priority};
            """, parameters.ToArray());
    }

    private static bool HasIdentity(PageType type, Layout layout, List<string> missing) =>
        layout.Available(type.Table, ["id"], missing).Length != 0;

    private static string PageColumns(PageType type, Layout layout, List<string> missing)
    {
        var labels = layout.Available(type.Table, type.Selectors.Concat(type.Labels), missing).ToList();
        if (type.Table == DyncUiAdapter.Page)
            labels.AddRange(new[] { "page_id", "iden", "page_no", "version" }.Where(n => layout.Has(type.Table, n)));
        return string.Join(", ", labels.Select(c => $"CONVERT(nvarchar(256),p.[{c}]) AS [p_{c}]")
            .Prepend("CONVERT(nvarchar(max),p.[id]) AS pageId"));
    }
}
