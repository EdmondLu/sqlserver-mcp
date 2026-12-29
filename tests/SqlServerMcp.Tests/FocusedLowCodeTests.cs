using System.Globalization;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Extensions.LowCode;
using SqlServerMcp.Infrastructure;
using Xunit.Abstractions;

namespace SqlServerMcp.Tests;

public sealed class FocusedLowCodeTests(ITestOutputHelper output)
{
    private static readonly string Padding = new('z', 3000);
    private static readonly string Design = $$"""
        {"description":"{{Padding}}","columnsConfig":[
          {"field":"amount","disabled":"lockAmount"},{"field":"amountTax","disabled":"lockAmountTax"}]}
        """;
    private static readonly string Runtime = $$"""{"description":"{{Padding}}","field":"amount","hidden":false}""";

    [Fact]
    public async Task FullKeepsAllEvidenceButStillFiltersBindingsWhenFieldsAreSupplied()
    {
        var original = Assert.Single((await Inspect(null)).Pages).Evidence;
        var full = Assert.Single((await Inspect(["amount"], "full")).Pages).Evidence;
        Assert.Contains(original.SelectMany(e => e.Bindings ?? []), b => b.Field == "amountTax");
        Assert.Equal(["amount", "amount"], full.SelectMany(e => e.Bindings ?? []).Select(b => b.Field));
        Assert.Equal(original.Select(e => (e.SourceId, e.Column, e.Snippet)),
            full.Select(e => (e.SourceId, e.Column, e.Snippet)));
        Assert.Equal(Design, full.Single(e => e.Table == DyncUiAdapter.Page).Snippet);
        Assert.Equal(Runtime, full.Single(e => e.SourceId == "grid").Snippet);
        Assert.Contains(full, e => e.SourceId == "tax" && e.Snippet == "return row.taxLocked");
        Assert.Contains(full, e => e.SourceId == "tax" && e.Column == "name");
        Assert.Contains(full, e => e.Table == DyncUiAdapter.Event);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("auto")]
    [InlineData("focused")]
    public async Task FocusKeepsBothSourcesAndLinkedScriptWithLessThanHalfTheBytes(string? detailLevel)
    {
        var result = await Inspect(["amount"], detailLevel);
        Assert.False(result.Incomplete);
        var page = Assert.Single(result.Pages);
        Assert.Equal("dyncui:page:id:p", page.PageRef);
        var design = Assert.Single(page.Evidence, e => e.Table == DyncUiAdapter.Page);
        var grid = Assert.Single(page.Evidence, e => e.Table == DyncUiAdapter.Chart);
        Assert.Equal("p", design.SourceId);
        Assert.Equal("grid", grid.SourceId);
        Assert.Equal("Grid", grid.Labels["control_name"]);
        foreach (var row in new[] { design, grid })
        {
            Assert.Equal("json_config", row.Column);
            Assert.Equal("amount", Assert.Single(row.Bindings!).Field);
            Assert.Equal("matched", Coverage(result, row.Table).BindingStatus!["amount"]);
        }
        var binding = design.Bindings![0];
        Assert.Equal("disabled", binding.Property);
        Assert.Equal("lockAmount", binding.Value.GetString());
        Assert.Equal("lock", binding.MatchingScriptId);
        Assert.Equal("hidden", grid.Bindings![0].Property);
        Assert.False(grid.Bindings![0].Value.GetBoolean());
        var script = Assert.Single(page.Evidence, e => e.Table == DyncUiAdapter.Code && e.Column == "script");
        Assert.Equal(binding.MatchingScriptId, script.SourceId);
        Assert.Contains("return row.closed", script.Snippet);
        Assert.DoesNotContain(page.Evidence, e => e.SourceId == "tax" || e.Table == DyncUiAdapter.Event);

        var options = new JsonSerializerOptions(JsonResponse.Options) { WriteIndented = false };
        var full = JsonSerializer.SerializeToUtf8Bytes(await Inspect(["amount"], "full"), options);
        var focused = JsonSerializer.SerializeToUtf8Bytes(result, options);
        output.WriteLine($"UTF-8 bytes, full -> {detailLevel ?? "default"}: {full.Length} -> {focused.Length}");
        Assert.True(focused.Length * 2 < full.Length);
        Assert.DoesNotContain(new string('z', 1000), System.Text.Encoding.UTF8.GetString(focused));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyRelevantEvidenceSpendsTheFocusedRowBudget(bool includeTax)
    {
        // Page, controls, code and events contribute 1 + 2 + 4 + 1 rows.
        // Three are relevant to amount alone, five when amountTax is requested too.
        const int maxRows = 4;
        var tax = Hit("taxGrid", "json_config", """{"field":"amountTax","hidden":true}""");
        tax["s_control_name"] = "TaxGrid";
        string[] fields = includeTax ? ["amount", "amountTax"] : ["amount"];
        var result = await Inspect(fields, maxRows: maxRows, extraControl: tax);

        var evidence = Assert.Single(result.Pages).Evidence;
        Assert.Equal(includeTax ? maxRows : 3, evidence.Count);
        Assert.Contains(evidence, e => e.SourceId == "p");
        Assert.Contains(evidence, e => e.SourceId == "grid");
        Assert.Equal(includeTax, evidence.Any(e => e.SourceId == "taxGrid"));
        var script = Assert.Single(evidence, e => e.Column == "script");
        if (!includeTax) Assert.Equal("lock", script.SourceId);
        Assert.Equal(includeTax, result.Truncated);
        Assert.Equal(includeTax, result.Incomplete);
        Assert.Equal(includeTax, Coverage(result, DyncUiAdapter.Code).Truncated);
        Assert.DoesNotContain(result.Coverage, c => c.Truncated && c.Source != $"dyncui:page/{DyncUiAdapter.Code}");
    }

    [Theory]
    [InlineData(false, "no_matching_binding")]
    [InlineData(true, "inconclusive")]
    public async Task AFieldMissDistinguishesCompleteAndClippedSources(bool clipped, string expected)
    {
        var result = await Inspect(["missing"], clipped: clipped);
        Assert.Equal("no_matching_binding", Coverage(result, DyncUiAdapter.Page).BindingStatus!["missing"]);
        var chart = Coverage(result, DyncUiAdapter.Chart);
        Assert.Equal(expected, chart.BindingStatus!["missing"]);
        Assert.Equal(clipped, chart.Truncated);
        Assert.Equal(clipped, result.Incomplete);
        var evidence = Assert.Single(result.Pages).Evidence;
        Assert.Empty(evidence.SelectMany(e => e.Bindings ?? []));
        Assert.DoesNotContain(evidence, e => e.Table == DyncUiAdapter.Code);
        if (clipped)
            Assert.Contains(evidence, e => e.SourceId == "grid" && e.JsonStatus == "clipped");
    }

    [Theory]
    [InlineData("0", false)]
    [InlineData("1", true)]
    public async Task DisabledOrOverloadedMethodsStayVisibleWithoutAUniqueLink(string usable, bool overload)
    {
        var result = await Inspect(["amount"], "focused", usable: usable, overload: overload);
        var evidence = Assert.Single(result.Pages).Evidence;
        var binding = Assert.Single(evidence.Single(e => e.Table == DyncUiAdapter.Page).Bindings!);
        Assert.Null(binding.MatchingScriptId);
        var scripts = evidence.Where(e => e.Table == DyncUiAdapter.Code && e.Column == "script").ToArray();
        Assert.Equal(usable, scripts.Single(e => e.SourceId == "lock").Labels["usable"]);
        Assert.Equal(overload, scripts.Any(e => e.SourceId == "second"));
        Assert.DoesNotContain(scripts, e => e.SourceId == "tax");
    }

    [Fact]
    public async Task ExplicitFocusRequiresFields()
    {
        var error = await Assert.ThrowsAsync<SqlMcpException>(() => Inspect(null, "focused"));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
        Assert.Contains("exact", error.Hint);
        Assert.Contains("fields", error.Hint);
        Assert.Contains("omit", error.Hint, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("dyncui:Sample", "overview", false, "auto")]
    [InlineData("dep:form:123", "summary", false, "auto")]
    [InlineData("dyncui:Sample", "standard", true, "auto")]
    [InlineData("dyncui:Sample", "detailed", true, "auto")]
    [InlineData("dyncui:Sample", "focused", false, "exact")]
    [InlineData("dep:form:123", "focused", false, "DEP")]
    [InlineData("dep:form:123", " FOCUSED ", true, "DEP")]
    public async Task InvalidPageModeGivesAnActionBeforeMetadataReads(
        string pageRef, string detail, bool withFields, string action)
    {
        var selection = PageSelection.Resolve(["dep", "dyncui"], null, pageRef);
        var analysis = new LowCodeAnalysis(new ExecutionLimits(new LimitOptions()), true,
            (_, _) => throw new InvalidOperationException("No SQL lookup expected."));
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            analysis.RunAsync(selection, null, 1, default, withFields ? ["internalField"] : null, detail));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
        Assert.Contains(action, error.Hint);
        Assert.Contains("detailLevel", error.Hint);
        Assert.DoesNotContain("internalField", error.Hint);
        Assert.DoesNotContain(pageRef, error.Hint);
    }

    [Fact]
    public async Task AutoPreservesDepFormSqlEvenWithFields()
    {
        var selection = PageSelection.Resolve(["dep", "dyncui"], null, "dep:form:id:p");
        var analysis = new LowCodeAnalysis(new ExecutionLimits(new LimitOptions()), true, (command, _) =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Task.FromResult(new[] { "id", "list_sql" }.Select(c =>
                    new LowCodeRow { ["tableName"] = DepAdapter.Form, ["columnName"] = c }).ToList());
            return Task.FromResult<List<LowCodeRow>>(command.Sql.Contains("=@key")
                ? [new() { ["pageId"] = "p" }] : [Hit("p", "list_sql", "SELECT 1")]);
        });
        var result = await analysis.RunAsync(selection, null, 1, default, ["amount"]);
        Assert.Equal("SELECT 1", Assert.Single(Assert.Single(result.Pages).Evidence).Snippet);
    }

    private static SourceCoverage Coverage(LowCodeResult result, string table) =>
        result.Coverage.Single(c => c.Source == $"dyncui:page/{table}");

    private static Task<LowCodeResult> Inspect(string[]? fields, string? detailLevel = null,
        bool clipped = false, string usable = "1", bool overload = false, int maxRows = 500,
        LowCodeRow? extraControl = null)
    {
        var analysis = new LowCodeAnalysis(new ExecutionLimits(new LimitOptions { MaxTextLength = 4096, MaxRows = maxRows }), true,
            (command, _) => Task.FromResult(Read(command.Sql)));
        var selection = PageSelection.Resolve(["dyncui"], null, "dyncui:page:id:p");
        return analysis.RunAsync(selection, null, 1, default, fields, detailLevel);

        List<LowCodeRow> Read(string sql)
        {
            if (sql.Contains("sys.tables"))
            {
                var tables = new Dictionary<string, string>
                {
                    [DyncUiAdapter.Page] = "id app_code page_name usable json_config",
                    [DyncUiAdapter.Chart] = "id dync_ui_id control_name version json_config",
                    [DyncUiAdapter.Code] = "id dync_ui_id name script usable",
                    [DyncUiAdapter.Event] = "id dync_ui_id sql_name sql_event sql_text usable",
                    [LowCodeSql.Menu] = "id menu_name menu_route menu_code"
                };
                return tables.SelectMany(t => t.Value.Split(' ').Select(c =>
                    new LowCodeRow { ["tableName"] = t.Key, ["columnName"] = c })).ToList();
            }
            if (sql.Contains("=@key"))
                return [new() { ["pageId"] = "p", ["p_page_name"] = "Sample" }];
            if (sql.Contains($"[{LowCodeSql.Menu}]")) return [];
            if (sql.Contains($"[{DyncUiAdapter.Event}]")) return [Hit("event", "sql_text", "SELECT 1")];
            if (sql.Contains($"[{DyncUiAdapter.Chart}]"))
            {
                var grid = Hit("grid", "json_config", Runtime);
                grid["s_control_name"] = "Grid";
                if (clipped) grid["textUnits"] = "500000";
                return extraControl == null ? [grid] : [grid, extraControl];
            }
            if (sql.Contains($"[{DyncUiAdapter.Code}]"))
            {
                var methods = new List<(string Id, string Name, string Body, string Usable)>
                {
                    ("tax", "lockAmountTax(row)", "return row.taxLocked", "1"),
                    ("lock", "lockAmount(row)", "return row.closed", usable)
                };
                if (overload) methods.Add(("second", "lockAmount()", "return true", "1"));
                // The evidence query returns script bodies and names as separate rows.
                return new[] { "script", "name" }.SelectMany(column => methods.Select(method =>
                {
                    var row = Hit(method.Id, column, column == "script" ? method.Body : method.Name);
                    row["s_name"] = method.Name;
                    row["s_usable"] = method.Usable;
                    return row;
                })).ToList();
            }
            Assert.Contains($"[{DyncUiAdapter.Page}]", sql);
            return [Hit("p", "json_config", Design)];
        }
    }

    private static LowCodeRow Hit(string id, string column, string value) => new()
    {
        ["pageId"] = "p", ["sourceId"] = id, ["sourceColumn"] = column, ["snippet"] = value,
        ["snippetStart"] = "1", ["textUnits"] = value.Length.ToString(CultureInfo.InvariantCulture)
    };
}
