using System.Text.Json;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Extensions.LowCode;

namespace SqlServerMcp.Tests;

public sealed class LowCodeMenuStorageTests
{
    private const string Suffix = "_uuid_11111111-2222-3333-4444-555555555555";
    private static Dictionary<string, HashSet<string>> Schema() => new()
    {
        ["sm_menu"] = ["id", "menu_code", "menu_name", "page_id", "menu_route", "usable"],
        ["sm_menu_parameter"] = ["menu_id", "param_id", "param_value"],
        ["sm_page_parameter"] = ["id", "page_id", "menu_id", "param_code"],
        ["sm_page"] = ["id", "page_code", "page_route"],
        [DepAdapter.Query] = ["id", "query_no"],
        [DepAdapter.Form] = ["id", "no"],
        [DyncUiAdapter.Page] = ["id", "page_name", "app_code"]
    };

    private static void ParseSql(string sql)
    {
        var tree = new TSql160Parser(true).Parse(new StringReader(sql), out var errors);
        Assert.Empty(errors);
        var batch = Assert.Single(Assert.IsType<TSqlScript>(tree).Batches);
        Assert.IsType<SelectStatement>(Assert.Single(batch.Statements));
    }

    [Theory]
    [InlineData("query", "QueryNo", "query_no")]
    [InlineData("form", "FormNo", "no")]
    [InlineData("page", "menu_route", "page_name")]
    public async Task MenuLookupAndReverseScanAgreeOnOneScopedPage(string kind, string source, string column)
    {
        const string lookup = "Sample'Link";
        var key = kind == "page" ? "Panel" : "0072";
        var menu = new LowCodeRow { ["id"] = "m", ["menu_name"] = lookup };
        if (kind == "page")
            menu["menu_route"] = "DyncUI/Single/Alpha/Panel" + Suffix + "?amount=9471";
        else
            menu["menu_targets"] = $$"""[{"param_code":"{{source}}","param_value":"{{key}}"}]""";
        var lookups = 0;
        var reverse = 0;
        var selection = PageSelection.Resolve(["dep", "dyncui"], null, "menu:" + lookup);
        var analysis = new LowCodeAnalysis(new ExecutionLimits(new LimitOptions()), false, (cmd, _) => Task.FromResult(Read(cmd)));
        var result = await analysis.RunAsync(selection, null, 1, CancellationToken.None);
        Assert.Equal("resolved", result.Status);
        Assert.Equal(1, lookups);
        Assert.Equal(1, reverse);
        var page = Assert.Single(result.Pages);
        Assert.Equal(kind, page.Kind);
        Assert.Equal(source, Assert.Single(page.Menus).MatchedBy, ignoreCase: true);
        Assert.Single(Assert.Single(result.MenuCandidates!).Targets);
        Assert.DoesNotContain("9471", JsonSerializer.Serialize(result));

        List<LowCodeRow> Read(LowCodeCommand cmd)
        {
            ParseSql(cmd.Sql);
            if (cmd.Sql.Contains("sys.tables"))
            {
                var tables = cmd.Parameters.Select(p => (string)p.Value).ToHashSet();
                Assert.Contains("sm_page", tables);
                Assert.Contains("sm_page_parameter", tables);
                return Schema().Where(t => tables.Contains(t.Key)).SelectMany(t => t.Value.Select(c =>
                    new LowCodeRow { ["tableName"] = t.Key, ["columnName"] = c })).ToList();
            }
            if (cmd.Sql.Contains("=@menu"))
            {
                Assert.DoesNotContain(lookup, cmd.Sql);
                Assert.Contains(cmd.Parameters, p => p.ParameterName == "@menu" && lookup.Equals(p.Value));
                Assert.Contains("LEFT JOIN dbo.[sm_page] p ON p.[id]=m.[page_id]", cmd.Sql);
                Assert.Contains("FOR JSON PATH", cmd.Sql);
                return [menu];
            }
            if (cmd.Sql.Contains("=@key"))
            {
                lookups++;
                Assert.Contains($"p.[{column}])=@key", cmd.Sql);
                Assert.Contains(cmd.Parameters, p => p.ParameterName == "@key" && key.Equals(p.Value));
                var row = new LowCodeRow { ["pageId"] = "target", ["p_" + column] = key };
                if (kind == "page")
                {
                    Assert.Contains("AND p.[app_code]=@app", cmd.Sql);
                    Assert.Contains(cmd.Parameters, p => p.ParameterName == "@app" && "Alpha".Equals(p.Value));
                    row["p_app_code"] = "Alpha";
                }
                return [row];
            }
            if (!cmd.Sql.Contains("OFFSET @skip")) return [];
            reverse++;
            Assert.Single(cmd.Parameters, p => key.Equals(p.Value));
            if (kind == "page")
            {
                Assert.DoesNotContain("sm_menu_parameter", cmd.Sql);
                Assert.Contains("p.[page_code]", cmd.Sql);
                Assert.Contains("m.[menu_route]", cmd.Sql);
            }
            else
            {
                Assert.Contains($"N'{source}'", cmd.Sql);
                Assert.DoesNotContain(kind == "form" ? "QueryNo" : "FormNo", cmd.Sql);
                Assert.Contains("IN (@k0)", cmd.Sql);
                Assert.DoesNotContain("dbo.[sm_page]", cmd.Sql);
            }
            return [menu];
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SeparateParametersStayScopedAndDoNotMultiplyMenuRowsOrKeys(bool scoped)
    {
        var tables = Schema();
        if (!scoped) tables["sm_page_parameter"].Remove("menu_id");
        var missing = new List<string>();
        const string key = "ref'7";
        var pages = DepAdapter.Types.Select(t => new LowCodePage(t, t.Kind,
            new() { ["no"] = key, ["query_no"] = key })).ToArray();
        var cmd = LowCodeMenus.Query(new(tables), pages, 9, missing, skip: 27)!;
        ParseSql(cmd.Sql);
        Assert.Empty(missing);
        Assert.Contains("pp.[id]=mp.[param_id] AND pp.[page_id]=m.[page_id]", cmd.Sql);
        Assert.Equal(scoped, cmd.Sql.Contains("AND (pp.[menu_id] IS NULL OR pp.[menu_id]=m.[id])"));
        Assert.Contains("mp.[menu_id]=m.[id]", cmd.Sql);
        Assert.Contains("SELECT DISTINCT TOP", cmd.Sql);
        Assert.Contains("FOR JSON PATH) AS [menu_targets]", cmd.Sql);
        Assert.Contains("EXISTS (SELECT 1 FROM dbo.[sm_menu_parameter]", cmd.Sql);
        Assert.Contains("ORDER BY m.[id] OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY", cmd.Sql);
        Assert.DoesNotContain("sm_page_default_parameter", cmd.Sql);
        Assert.DoesNotContain("BillTypeNo", cmd.Sql);
        Assert.DoesNotContain(key, cmd.Sql);
        Assert.Equal(4, cmd.Parameters.Length); // Raw and URL-escaped key, skip and take.
        Assert.Single(cmd.Parameters, p => Uri.EscapeDataString(key).Equals(p.Value));
        Assert.Contains(cmd.Parameters, p => p.ParameterName == "@skip" && (int)p.Value == 27);
        Assert.Contains(cmd.Parameters, p => p.ParameterName == "@take" && (int)p.Value == 10);
        Assert.Single(cmd.Parameters, p => key.Equals(p.Value));
    }

    [Fact]
    public void MixedBatchReusesBoundKeysAndKeepsKindsSeparate()
    {
        var query = DepAdapter.Types.Single(t => t.Kind == "query");
        var pages = Enumerable.Range(0, 50).SelectMany(i => new[]
        {
            new LowCodePage(query, $"q{i}", new() { ["query_no"] = $"Key{i}" }),
            new LowCodePage(DyncUiAdapter.Types[0], $"p{i}", new() { ["app_code"] = "Alpha", ["page_name"] = $"Key{i}" })
        }).ToArray();
        var cmd = LowCodeMenus.Query(new(Schema()), pages, 256, [])!;
        ParseSql(cmd.Sql);
        Assert.Equal(52, cmd.Parameters.Length);
        Assert.DoesNotContain("Key49", cmd.Sql);
        Assert.Contains("N'QueryNo'", cmd.Sql);
        Assert.DoesNotContain("N'FormNo'", cmd.Sql);
        Assert.Contains("m.[menu_route] LIKE N'%=%'", cmd.Sql);
        Assert.Contains("p.[page_code]", cmd.Sql);
    }

    [Fact]
    public void MissingParameterJoinDoesNotReadUnscopedValuesOrDisableLegacyStorage()
    {
        var schema = Schema();
        schema["sm_page_parameter"].Remove("page_id");
        schema["sm_menu"].Add("menu_params");
        var missing = new List<string>();
        var cmd = LowCodeMenus.Query(new(schema), [], 4, missing, "Example")!;
        ParseSql(cmd.Sql);
        Assert.Contains("sm_page_parameter.page_id", missing);
        Assert.DoesNotContain("param_value", cmd.Sql);
        Assert.Contains("m.[menu_params]", cmd.Sql);
        var issues = new List<string>();
        var menu = LowCodeMenus.Parse(new()
        {
            ["menu_route"] = "/view?QueryNo=A%2BB&amount=9471",
            ["menu_params"] = """{"queryNo":"A+B","formNo":71,"amount":9471}"""
        }, issues);
        Assert.Empty(issues);
        Assert.Equal(2, menu.Targets.Length);
        Assert.Contains(new MenuTarget("query", "A+B"), menu.Targets);
        Assert.Contains(new MenuTarget("form", "71"), menu.Targets);
        Assert.DoesNotContain("9471", JsonSerializer.Serialize(menu));
    }

    [Fact]
    public void DuplicateNumbersCollapseButDistinctTargetsAndKindsSurvive()
    {
        var row = new LowCodeRow
        {
            ["menu_route"] = "queryNo=8&amount=9471",
            ["menu_targets"] = """
                [{"param_code":"QueryNo","param_value":"8"},{"param_code":"queryNO","param_value":" 8 "},
                 {"param_code":"FormNo","param_value":"8"},{"param_code":"QueryNo","param_value":"80"},
                 {"param_code":"amount","param_value":"9471"},{"param_code":"OtherQueryNo","param_value":"9"}]
                """
        };
        var issues = new List<string>();
        var candidate = LowCodeMenus.Parse(row, issues);
        Assert.Empty(issues);
        Assert.Equal(3, candidate.Targets.Length);
        Assert.DoesNotContain("9471", JsonSerializer.Serialize(candidate));
        var pages = new[] { "8", "80", "800" }.Select(k =>
            new LowCodePage(DepAdapter.Types.Single(t => t.Kind == "query"), k, new() { ["query_no"] = k })).ToArray();
        var coverage = new SourceCoverage("sm_menu");
        LowCodeMenus.Attach(row, pages, coverage, 1);
        Assert.Equal(1, coverage.Rows);
        Assert.False(coverage.Truncated);
        Assert.Equal([1, 1, 0], pages.Select(p => p.Menus.Count));
    }

    [Fact]
    public async Task DifferentNumbersOnOneMenuRemainAmbiguousBeforeReadingEvidence()
    {
        var selection = PageSelection.Resolve(["dep"], null, "menu:Example");
        var analysis = new LowCodeAnalysis(new ExecutionLimits(new LimitOptions()), false, (cmd, _) => Task.FromResult(Read(cmd)));
        var result = await analysis.RunAsync(selection, null, 1, CancellationToken.None);
        Assert.Equal("ambiguous", result.Status);
        Assert.Null(result.PageRef);
        Assert.Single(result.MenuCandidates!);
        Assert.Equal(["71", "72"], result.Pages.Select(p => p.Id));

        List<LowCodeRow> Read(LowCodeCommand cmd)
        {
            ParseSql(cmd.Sql);
            if (cmd.Sql.Contains("sys.tables"))
                return Schema().SelectMany(t => t.Value.Select(c =>
                    new LowCodeRow { ["tableName"] = t.Key, ["columnName"] = c })).ToList();
            if (cmd.Sql.Contains("=@menu"))
                return [new() { ["menu_targets"] = """
                    [{"param_code":"QueryNo","param_value":"71"},{"param_code":"QueryNo","param_value":"72"}]
                    """ }];
            Assert.Contains("p.[query_no])=@key", cmd.Sql);
            return [new() { ["pageId"] = (string)cmd.Parameters.Single(p => p.ParameterName == "@key").Value }];
        }
    }

    [Fact]
    public void TargetBoundAndCorruptProjectionReportIncompleteEvidenceWithoutEchoingValues()
    {
        var issues = new List<string>();
        var entries = Enumerable.Range(1, 101).Select(i => new { param_code = "QueryNo", param_value = i });
        var menu = LowCodeMenus.Parse(new() { ["menu_targets"] = JsonSerializer.Serialize(entries) }, issues);
        Assert.Equal(100, menu.Targets.Length);
        Assert.Single(issues);
        var bad = LowCodeMenus.Parse(new() { ["menu_targets"] = "[9471" }, issues);
        Assert.Empty(bad.Targets);
        var clipped = new { param_code = "FormNo", param_value = "9471".PadRight(257) };
        var prefix = LowCodeMenus.Parse(new() { ["menu_targets"] = JsonSerializer.Serialize(new[] { clipped }) }, issues);
        Assert.Empty(prefix.Targets);
        Assert.Equal(3, issues.Count);
        Assert.DoesNotContain("9471", string.Join(" ", issues));
    }

    [Fact]
    public void EquivalentFallbacksRetainTheirOwnEvidenceButConflictingCodesAreInconclusive()
    {
        var issues = new List<string>();
        var byCode = LowCodeMenus.Parse(new() { ["menu_code"] = "DyncUI.Gray.View.2.3" }, issues);
        var byPage = LowCodeMenus.Parse(new() { ["page_code"] = "dync-Gray-View" }, issues);
        var key = Assert.Single(byCode.Targets.Concat(byPage.Targets).Distinct());
        var page = new LowCodePage(DyncUiAdapter.Types[0], "p", new() { ["app_code"] = "Gray", ["page_name"] = "View" });
        byCode.Attach(page, key);
        byPage.Attach(page, key);
        Assert.Equal(["menu_code", "page_code"], page.Menus.Select(m => m.MatchedBy));
        Assert.Empty(issues);
        var conflict = LowCodeMenus.Parse(new()
        {
            ["menu_code"] = "DyncUI.Gray.View.2.3", ["page_code"] = "dync-Red-View"
        }, issues);
        Assert.Empty(conflict.Targets);
        Assert.Single(issues);
    }

    [Theory]
    [InlineData("DyncUI/Single/Alpha/Panel" + Suffix, "Panel")]
    [InlineData("/DyncUI/Single/Alpha/Panel" + Suffix + "?tab=2", "Panel")]
    [InlineData("/prefix/DyncUI/Single/Alpha/Panel_uuid_text", "Panel_uuid_text")]
    [InlineData("DyncUI/Single/Alpha/Panel" + Suffix + "_copy", "Panel" + Suffix + "_copy")]
    [InlineData("DyncUI/Single/Alpha/Panel_uuid_11111111222233334444555555555555", "Panel_uuid_11111111222233334444555555555555")]
    public void ExplicitRouteTakesPriorityAndOnlyRemovesTerminalDashedGuid(string route, string key)
    {
        var row = new LowCodeRow
        {
            ["menu_route"] = route, ["menu_code"] = "DyncUI.Beta.Panel.2.3",
            ["page_code"] = "dync-Beta-Panel", ["page_route"] = "Beta-Panel"
        };
        var pages = new[] { "Alpha", "Beta", "" }.Select(app => new LowCodePage(DyncUiAdapter.Types[0],
            app, new() { ["app_code"] = app, ["page_name"] = key })).ToArray();
        var coverage = new SourceCoverage("sm_menu");
        LowCodeMenus.Attach(row, pages, coverage, 1);
        Assert.Empty(coverage.Issues);
        Assert.Equal("menu_route", Assert.Single(pages[0].Menus).MatchedBy);
        Assert.Empty(pages[1].Menus);
        Assert.Empty(pages[2].Menus);
    }

    [Theory]
    [InlineData("DyncUI.Alpha.Panel.2.3", null, "menu_code")]
    [InlineData("Link", "dync-Alpha-Panel", "page_code")]
    [InlineData("Alpha.Panel", null, null)]
    [InlineData("DyncUI.Alpha.Panel.x.y", null, null)]
    [InlineData("Panel", "Alpha-Panel", null)]
    public void FallbackRequiresAnExplicitDynamicCode(string code, string? pageCode, string? expected)
    {
        var row = new LowCodeRow
        {
            ["menu_name"] = "Alpha.Panel", ["menu_code"] = code,
            ["page_code"] = pageCode, ["page_route"] = "Alpha-Panel"
        };
        var page = new LowCodePage(DyncUiAdapter.Types[0], "p", new() { ["app_code"] = "Alpha", ["page_name"] = "Panel" });
        LowCodeMenus.Attach(row, [page], new SourceCoverage("sm_menu"), 1);
        Assert.Equal(expected, page.Menus.SingleOrDefault()?.MatchedBy);
    }
}
