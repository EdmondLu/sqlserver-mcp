using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Extensions.LowCode;

namespace SqlServerMcp.Tests;

public sealed class DepInspectionEvidenceTests
{
    private const string Related = "control_related_field_list";
    private const string AutoFill = "control_auto_fill_field_list";
    private static readonly PageType Form = DepAdapter.Types.Single(t => t.Table == DepAdapter.Form);

    [Theory]
    [InlineData(Related)]
    [InlineData(AutoFill)]
    public void LinkAloneCanProduceAnIdentifiableBoundedRow(string link)
    {
        var layout = new Layout(new()
        {
            [DepAdapter.Form] = ["id"],
            [DepAdapter.Field] = ["id", "form_id", "table_id", "usable", link]
        });
        var query = Query(DepAdapter.Field, layout, null, []);
        Assert.Contains("JOIN dbo.[pb_web_form_field] s ON s.[form_id]=p.[id]", query.Sql);
        Assert.Contains("s.[id]) AS sourceId", query.Sql);
        Assert.Contains($"CROSS APPLY (VALUES (0,N'{link}',CONVERT(nvarchar(max),s.[{link}])", query.Sql);
        Assert.Contains("WHERE CONVERT(nvarchar(max),p.[id])=@id AND DATALENGTH(v.body)>0", query.Sql);
        Assert.Contains("TOP (@take)", query.Sql);
        Assert.Contains("SUBSTRING(v.body,1,@width)", query.Sql);
        Assert.Contains("DATALENGTH(v.body)/2 AS textUnits", query.Sql);
        Assert.DoesNotContain("form'key", query.Sql);
        Assert.Contains(query.Parameters, p => p.ParameterName == "@id" && Equals(p.Value, "form'key"));
        Assert.Contains(query.Parameters, p => p.ParameterName == "@take" && Equals(p.Value, 4));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptionalMetadataAndLinksKeepCoverageCompleteAndFieldVersionsDistinct(bool extended)
    {
        var schema = Schema(extended);
        var fieldReads = 0;
        var analysis = new LowCodeAnalysis(new ExecutionLimits(new LimitOptions { MaxTextLength = 100 }), false, (command, _) =>
        {
            var sql = command.Sql;
            LowCodeAnalysisTests.ParseSql(sql);
            Assert.DoesNotContain("update_user", sql);
            Assert.DoesNotContain("creator", sql);
            if (sql.Contains("sys.tables"))
                return Task.FromResult(schema.SelectMany(t => t.Value.Select(c => new LowCodeRow
                    { ["tableName"] = t.Key, ["columnName"] = c })).ToList());
            if (!extended)
            {
                Assert.DoesNotContain("update_time", sql);
                Assert.DoesNotContain(Related, sql);
                Assert.DoesNotContain(AutoFill, sql);
            }
            var rows = new List<LowCodeRow>();
            if (sql.Contains("=@key"))
            {
                Assert.Contains("[p_version_number]", sql);
                var page = new LowCodeRow { ["pageId"] = "F", ["p_no"] = "N", ["p_version_number"] = "7" };
                if (extended)
                {
                    Assert.Contains("p.[update_time],126) AS [p_update_time]", sql);
                    page["p_update_time"] = "2026-04-01T12:00:00";
                }
                rows.Add(page);
            }
            else if (sql.Contains("JOIN dbo.[pb_web_form_field]"))
            {
                fieldReads++;
                Assert.Contains("N'field_name'", sql);
                Assert.Contains("N'field_caption'", sql);
                Assert.Contains("[s_field_name]", sql);
                Assert.Contains("[s_table_id]", sql);
                Assert.Contains("[s_usable]", sql);
                Assert.DoesNotContain("DISTINCT", sql);
                if (extended)
                {
                    Assert.Contains("s.[update_time],126) AS [s_update_time]", sql);
                    foreach (var link in new[] { Related, AutoFill })
                    {
                        Assert.Equal(2, sql.Split($"s.[{link}]").Length);
                        Assert.True(sql.IndexOf($"N'{link}'", StringComparison.Ordinal) <
                            sql.IndexOf("N'field_name'", StringComparison.Ordinal));
                    }
                    Assert.Contains(command.Parameters, p => p.ParameterName == "@width" && Equals(p.Value, 100));
                    rows.Add(new() { ["pageId"] = "F", ["sourceId"] = "1", ["s_field_name"] = "amount",
                        ["s_usable"] = "0", ["s_update_time"] = "2026-04-02T12:00:00",
                        ["sourceColumn"] = Related, ["snippetStart"] = "1", ["textUnits"] = "250",
                        ["snippet"] = new string('x', 100) });
                    rows.Add(new() { ["pageId"] = "F", ["sourceId"] = "2", ["s_field_name"] = "amount",
                        ["s_usable"] = "1", ["sourceColumn"] = AutoFill, ["snippetStart"] = "1",
                        ["textUnits"] = "2", ["snippet"] = "[]" });
                }
            }
            else if (sql.Contains("JOIN dbo.[pb_web_form_tool]"))
            {
                Assert.Equal(extended, sql.Contains("[s_usable]"));
                Assert.Equal(extended, sql.Contains("[s_name]"));
                if (extended)
                {
                    Assert.Contains("s.[update_time],126) AS [s_update_time]", sql);
                    Assert.Contains("CONVERT(nvarchar(256),s.[name]) AS [s_name]", sql);
                    Assert.Contains(">512 THEN N'true' END AS [s_name_truncated]", sql);
                    rows.Add(new() { ["pageId"] = "F", ["sourceId"] = "T", ["s_name"] = "Refresh",
                        ["s_usable"] = "0", ["s_update_time"] = "2026-04-03T12:00:00",
                        ["sourceColumn"] = "sql", ["snippetStart"] = "1", ["textUnits"] = "8", ["snippet"] = "SELECT 1" });
                }
            }
            return Task.FromResult(rows);
        });
        var result = await analysis.RunAsync(PageSelection.Resolve(["dep"], null, "dep:form:id:F"),
            null, 1, CancellationToken.None);
        Assert.False(result.Incomplete);
        Assert.Equal(1, fieldReads);
        var fields = Assert.Single(result.Coverage, c => c.Source == "dep:form/pb_web_form_field");
        Assert.Equal(extended, fields.Columns.Contains(Related));
        Assert.Equal(extended, fields.Columns.Contains(AutoFill));
        var page = Assert.Single(result.Pages);
        Assert.Equal("7", page.Labels["version_number"]);
        Assert.Equal(extended, result.SnippetsTruncated);
        if (!extended)
            return;
        Assert.Equal("2026-04-01T12:00:00", page.Labels["update_time"]);
        var related = Assert.Single(page.Evidence, e => e.Column == Related);
        Assert.Equal("1", related.SourceId);
        Assert.Equal("0", related.Labels["usable"]);
        Assert.Equal("2026-04-02T12:00:00", related.Labels["update_time"]);
        Assert.True(related.SnippetTruncated);
        Assert.Equal(250, related.TextLengthUtf16);
        Assert.Equal("2", Assert.Single(page.Evidence, e => e.Column == AutoFill).SourceId);
        var button = Assert.Single(page.Evidence, e => e.Table == DepAdapter.Tool);
        Assert.Equal("Refresh", button.Labels["name"]);
        Assert.Equal("0", button.Labels["usable"]);
        Assert.Equal("2026-04-03T12:00:00", button.Labels["update_time"]);
    }

    [Fact]
    public void InspectDoesNotExtendTraceOrTheSharedSearchCatalog()
    {
        var layout = new Layout(Schema(true));
        foreach (var table in new[] { DepAdapter.Form, DepAdapter.Field, DepAdapter.Tool })
        {
            var missing = new List<string>();
            Query(table, layout, null, missing);
            var trace = Query(table, layout, "needle", missing);
            Assert.Empty(missing);
            Assert.Contains("CHARINDEX(n.needle,v.body)", trace.Sql);
            Assert.DoesNotContain(Related, trace.Sql);
            Assert.DoesNotContain(AutoFill, trace.Sql);
            Assert.DoesNotContain("update_time", trace.Sql);
            Assert.DoesNotContain("[s_name]", trace.Sql);
        }
        Assert.DoesNotContain(LowCodeCatalog.Build(["dep"]).Targets, t => t.TextColumn is Related or AutoFill);
    }

    private static LowCodeCommand Query(string table, Layout layout, string? keyword, List<string> missing)
    {
        var source = Form.Sources.Single(s => s.Table == table);
        if (keyword == null) source = DepAdapter.InspectionSource(source, layout);
        var command = LowCodeSql.Evidence(Form, source, layout, missing,
            keyword == null ? "form'key" : null, keyword, [], 3, 100, out _);
        Assert.NotNull(command);
        LowCodeAnalysisTests.ParseSql(command.Sql);
        return command;
    }

    private static Dictionary<string, HashSet<string>> Schema(bool extended)
    {
        var tables = Form.Sources.ToDictionary(s => s.Table, s =>
            new HashSet<string>([.. s.Columns, .. s.Labels, s.Key, "form_id"]));
        tables[DepAdapter.Form].UnionWith([.. Form.Selectors, .. Form.Labels, "bill_type_no"]);
        tables[DepAdapter.Filter].UnionWith(["source_id", "source_type"]);
        tables[LowCodeSql.Menu] = ["id", "menu_name", "menu_code", "menu_route", "menu_params"];
        if (!extended)
            tables[DepAdapter.Tool].Remove("usable");
        else
        {
            tables[DepAdapter.Field].UnionWith([Related, AutoFill]);
            tables[DepAdapter.Tool].Add("name");
            foreach (var columns in tables.Values)
                columns.UnionWith(["update_time", "update_user", "creator"]);
        }
        return tables;
    }
}
