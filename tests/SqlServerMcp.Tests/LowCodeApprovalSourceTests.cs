using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Extensions.LowCode;

namespace SqlServerMcp.Tests;

public sealed class LowCodeApprovalSourceTests
{
    private static readonly PageType Form = DepAdapter.Types.Single(t => t.Kind == "form");
    private static readonly Source Bill = Form.Sources.Single(s => s.Table == DepAdapter.Bill);

    private static readonly (string Table, string Names)[] Columns =
    [
        ("pb_web_form", "id no name main_table_name main_primary_key_name version_number usable"),
        ("sm_menu", "id page_id menu_code menu_name menu_route usable"),
        ("sm_menu_parameter", "menu_id param_id param_value"),
        ("sm_page_parameter", "id page_id menu_id param_code"),
        ("sm_page_default_parameter", "id param_code"),
        ("pbBillType", "sBillTypeNo sRelatedTableName sRelatedFieldName sAuditFinishEvent bUsable iVersion")
    ];

    [Theory]
    [InlineData(null)]
    [InlineData("ExampleStep")]
    public void JoinsBothParametersOnOneMenuForInspectAndTrace(string? keyword)
    {
        var meta = LowCodeSql.Metadata([Form]);
        Assert.Contains(meta.Parameters, p => Equals(p.Value, "sm_page_default_parameter"));
        var layout = new Layout(Columns.ToDictionary(x => x.Table, x => x.Names.Split(' ').ToHashSet()));
        var cmd = LowCodeSql.Evidence(Form, Bill, layout, [], keyword == null ? "F" : null,
            keyword, [], 10, 1000, out var path);
        Assert.NotNull(cmd);
        LowCodeAnalysisTests.ParseSql(cmd.Sql);
        Assert.Contains("fm.[menu_id]=bm.[id]", cmd.Sql);
        Assert.Contains("mb.[menu_id]=bm.[id]", cmd.Sql);
        Assert.Contains("fp.[page_id]=bm.[page_id]", cmd.Sql);
        Assert.Contains("fp.[menu_id] IS NULL OR fp.[menu_id]=bm.[id]", cmd.Sql);
        Assert.Contains("dp.[id]=mb.[param_id]", cmd.Sql);
        Assert.Contains("N'FormNo'", cmd.Sql);
        Assert.Contains("N'BillTypeNo'", cmd.Sql);
        Assert.Contains("s_menuCode", cmd.Sql);
        Assert.Contains("s_sRelatedFieldName", cmd.Sql);
        Assert.Contains("BillTypeNo", path);
        Assert.DoesNotContain("ExampleStep", cmd.Sql);
    }

    [Theory]
    [InlineData("sm_page_default_parameter")]
    [InlineData("sm_menu_parameter")]
    [InlineData("sm_page_parameter")]
    [InlineData("sm_menu")]
    public void SharedTableNamesNeverReplaceMissingKeys(string unavailable)
    {
        var layout = new Layout(Columns.Where(c => c.Table != unavailable)
            .ToDictionary(x => x.Table, x => x.Names.Split(' ').ToHashSet()));
        var missing = new List<string>();
        Assert.Null(DepAdapter.Join(Form, Bill, layout, missing));
        Assert.Contains(unavailable, missing);
    }

    [Fact]
    public void ExplicitBillKeyTakesPrecedence()
    {
        var columns = Columns.ToDictionary(x => x.Table, x => x.Names.Split(' ').ToHashSet());
        columns["pb_web_form"].Add("bill_type_no");
        var join = DepAdapter.Join(Form, Bill, new Layout(columns), []);
        Assert.NotNull(join);
        Assert.False(join.ViaMenu);
        Assert.Contains("bill_type_no", join.Sql);
        Assert.DoesNotContain("sm_menu", join.Sql);
    }

    [Fact]
    public void ParsesTemplateSlotsWithoutExecutingOrInventingProcedureCalls()
    {
        var result = DepAdapter.InspectApproval("""
            -- EXEC dbo.IgnoreComment :[Number]
            SELECT N'EXEC dbo.IgnoreString :[name]';
            DECLARE @n int = :[单号];
            EXEC dbo.CreateEntry @key = @n;
            EXEC dbo.ApplyEntry @key = @n, @actor = :[UserNo];
            EXEC(N'EXEC dbo.IgnoreDynamic');
            """, false);
        Assert.Equal("parsed", result.Status);
        Assert.True(result.TemplateParameters);
        Assert.Equal([new ProcedureCall("dbo.CreateEntry", 4), new ProcedureCall("dbo.ApplyEntry", 5)], result.StaticCalls);
        Assert.False(DepAdapter.InspectApproval("SELECT N':[x]' /* :[name] */", false).TemplateParameters);
        Assert.Empty(DepAdapter.InspectApproval("EXEC :[ProcName];", false).StaticCalls);
        Assert.Empty(DepAdapter.InspectApproval("EXEC dbo.OnlyPartial; SELECT :[arg]", true).StaticCalls);
    }

    [Fact]
    public async Task KeepsEachMenusBillEvidenceAndDoesNotResolveAnAbsentForm()
    {
        var calls = 0;
        Task<LowCodeResult> Inspect(string number) =>
            new LowCodeAnalysis(new ExecutionLimits(new LimitOptions()), true, (cmd, _) =>
            {
                LowCodeAnalysisTests.ParseSql(cmd.Sql);
                if (cmd.Sql.Contains("sys.tables"))
                    return Task.FromResult(Columns.SelectMany(x => x.Names.Split(' ').Select(c =>
                        new LowCodeRow { ["tableName"] = x.Table, ["columnName"] = c })).ToList());
                if (cmd.Sql.Contains("=@key"))
                    return Task.FromResult<List<LowCodeRow>>(number == "123" ?
                        [new() { ["pageId"] = "F", ["p_no"] = number }] : []);
                if (!cmd.Sql.Contains("[pbBillType]")) return Task.FromResult<List<LowCodeRow>>([]);
                calls++;
                return Task.FromResult(new[] { "A", "B" }.Select(k => new LowCodeRow
                {
                    ["pageId"] = "F", ["p_no"] = number, ["s_menuCode"] = $"Menu{k}", ["sourceId"] = $"Bill{k}",
                    ["sourceColumn"] = "sAuditFinishEvent", ["snippet"] = $"EXEC dbo.Step{k};",
                    ["snippetStart"] = "1", ["textUnits"] = "15"
                }).ToList());
            }).RunAsync(PageSelection.Resolve(["dep"], "dep", "dep:form:" + number), null, 1, default);

        Assert.Equal("not_found", (await Inspect("999")).Status);
        Assert.Equal(0, calls);
        var page = Assert.Single((await Inspect("123")).Pages);
        Assert.Equal(1, calls);
        Assert.Equal(2, page.Evidence.Count);
        foreach (var e in page.Evidence)
        {
            Assert.Equal("indirect", e.Relationship);
            Assert.Equal("Menu" + e.SourceId![^1], e.Labels["menuCode"]);
            Assert.Equal("dbo.Step" + e.SourceId[^1], Assert.Single(e.Approval!.StaticCalls).Name);
        }
    }
}
