using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using SqlServerMcp.Configuration;
using SqlServerMcp.Extensions.LowCode;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Tools;

namespace SqlServerMcp.Tests;

public sealed class LowCodeBindingFocusTests
{
    [Fact]
    public void ToolExposesOptionalFieldsWithoutMovingTheCancellationToken()
    {
        using var services = new ServiceCollection()
            .AddScoped<SqlServerToolService>(_ => throw new InvalidOperationException()).BuildServiceProvider();
        var method = typeof(V4Tools).GetMethod(nameof(V4Tools.InspectLowcodePage))!;
        var tool = McpServerTool.Create(method, (object?)null, new McpServerToolCreateOptions { Services = services });
        var schema = tool.ProtocolTool.InputSchema;
        var fields = schema.GetProperty("properties").GetProperty("fields");
        Assert.Contains("string", fields.GetProperty("items").GetRawText());
        Assert.DoesNotContain(schema.GetProperty("required").EnumerateArray(), x => x.GetString() == "fields");
        Assert.Equal(typeof(CancellationToken), method.GetParameters()[3].ParameterType);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("full")]
    public async Task FocusFindsLateColumnsInBothCopiesWithoutChangingTheDefaultBudget(string? detailLevel)
    {
        var prefix = string.Concat(Enumerable.Range(0, 120).Select(i => $$"""{"field":"other{{i}}","hidden":false},"""));
        var columns = prefix + """
            {"field":"totalExtra","hidden":true},{"field":"Total","disabled":true},{"disabled":true},
            {"field":"total","isHide":false,"isDisabled":"lockCell"},{"dataIndex":"ratio","readOnly":true}
            """;
        var design = """[{"control_name":"Grid","json_config":{"columnsConfig":[""" + columns + "]}}]";
        var runtime = Control("Grid", "[" + columns.Replace("\"isHide\":false", "\"isHide\":true") + "]");
        var original = await Inspect(design, controls: [runtime]);
        Assert.True(original.Truncated);
        var response = JsonSerializer.SerializeToElement(original, JsonResponse.Options);
        Assert.Contains("fields", response.GetProperty("bindingHint").GetString());
        Assert.All(original.Pages.Single().Evidence, e =>
        {
            Assert.Equal("bindings_clipped", e.JsonStatus);
            Assert.Equal(100, e.Bindings!.Length);
            Assert.Equal("other99", e.Bindings[^1].Field);
        });
        Assert.All(original.Coverage, c => Assert.Null(c.BindingStatus));

        var result = await Inspect(design, ["total", "ratio", "absent", "total"], [runtime], [Script("lockCell", "1")],
            detailLevel: detailLevel);
        Assert.False(result.Truncated);
        Assert.False(result.Incomplete);
        Assert.Equal(detailLevel == "full", result.SnippetsTruncated);
        Assert.Null(result.BindingHint);
        var page = Assert.Single(result.Pages);
        var designRow = page.Evidence.Single(e => e.Table == DyncUiAdapter.Page);
        var controlRow = page.Evidence.Single(e => e.Table == DyncUiAdapter.Chart);
        Assert.False(designRow.Bindings![0].Value.GetBoolean());
        Assert.True(controlRow.Bindings![0].Value.GetBoolean());
        Assert.Equal("2", controlRow.Labels["version"]);
        Assert.Equal("7", page.Labels["version"]);
        foreach (var row in new[] { designRow, controlRow })
        {
            Assert.Equal("parsed", row.JsonStatus);
            Assert.Equal(detailLevel is null, row.SnippetOmitted);
            Assert.DoesNotContain("total", row.Snippet);
            Assert.Equal(["total", "total", "ratio"], row.Bindings!.Select(b => b.Field));
            Assert.All(row.Bindings!, b => Assert.Equal("Grid", b.Control));
            Assert.EndsWith("[123]", row.Bindings![1].Path);
            Assert.Equal("id-lockCell", row.Bindings[1].MatchingScriptId);
            var status = Coverage(result, row.Table).BindingStatus!;
            Assert.Equal(3, status.Count);
            Assert.Equal("matched", status["total"]);
            Assert.Equal("no_matching_binding", status["absent"]);
        }
    }

    [Fact]
    public async Task OnlyEnabledScriptsLinkAndDisabledScriptsStayVisible()
    {
        var names = Enumerable.Range(0, 8).Select(i => $"onEdit{i}").ToArray();
        var json = JsonSerializer.Serialize(names.Select(name => new Dictionary<string, string>
            { ["prop"] = "x", ["_$hs_change"] = name }));
        var scripts = names.Select((n, i) => Script(n, i < 3 ? "1" : "0")).ToArray();
        var result = await Inspect(json, ["x"], scripts: scripts);
        var evidence = Assert.Single(result.Pages).Evidence;
        var bindings = evidence.Single(e => e.Table == DyncUiAdapter.Page).Bindings!;
        Assert.Equal(8, bindings.Length);
        Assert.Equal(5, evidence.Count(e => e.Table == DyncUiAdapter.Code && e.Labels["usable"] == "0"));
        Assert.Equal(scripts.Take(3).Select(s => s["sourceId"]), bindings.Take(3).Select(b => b.MatchingScriptId));
        Assert.All(bindings.Skip(3), b => Assert.Null(b.MatchingScriptId));
    }

    [Theory]
    [InlineData(false, null, true)]
    [InlineData(true, "true", true)]
    [InlineData(true, "0", false)]
    [InlineData(true, "False", false)]
    [InlineData(true, null, false)]
    [InlineData(true, "unknown", false)]
    public async Task MissingUsableColumnDiffersFromANullOrUnknownFlag(bool hasUsable, string? value, bool linked)
    {
        var result = await Inspect("""{"field":"x","disabled":"check"}""",
            scripts: [Script("check", value)], hasUsable: hasUsable);
        Assert.Equal("searched", Coverage(result, DyncUiAdapter.Code).Status);
        var binding = Assert.Single(result.Pages.Single().Evidence.First().Bindings!);
        Assert.Equal(linked ? "id-check" : null, binding.MatchingScriptId);
        Assert.Equal("check", binding.Value.GetString());
    }

    [Theory]
    [InlineData("1", 500)]
    [InlineData("0", 500)]
    [InlineData("1", 2)]
    public async Task AmbiguousAndTruncatedScriptSetsNeverProduceUniqueLinks(string flag, int maxRows)
    {
        var duplicate = Script("check", flag);
        duplicate["sourceId"] = "another";
        duplicate["s_name"] = "check()";
        var result = await Inspect("""{"field":"x","readOnly":"check"}""", ["x"],
            scripts: [Script("check", "1"), duplicate], maxRows: maxRows);
        Assert.Equal(maxRows == 2, Coverage(result, DyncUiAdapter.Code).Truncated);
        Assert.Null(Assert.Single(result.Pages.Single().Evidence.First().Bindings!).MatchingScriptId);
    }

    [Fact]
    public async Task FocusKeepsLiteralControlAndInlineHandlerWithoutGuessingOtherDescendantsOrExpressions()
    {
        const string json = """
            [{"field_name":"x","control":"edit","editor":{"_$hs_change":"edit","disabled":"edit(row)"},
              "nested":{"hidden":true}},{"field":"x","control":{"field":"other","isHide":true}}]
            """;
        var result = await Inspect(json, ["x"], scripts: [Script("edit", "1")]);
        var bindings = result.Pages.Single().Evidence.First().Bindings!;
        Assert.Equal(["control", "_$hs_change", "disabled"], bindings.Select(b => b.Property));
        Assert.Null(bindings[0].MatchingScriptId);
        Assert.Equal("id-edit", bindings[1].MatchingScriptId);
        Assert.Equal("edit(row)", bindings[2].Value.GetString());
        Assert.Null(bindings[2].MatchingScriptId);
    }

    [Theory]
    [InlineData("1", "id-edit")]
    [InlineData("0", null)]
    public async Task FocusFollowsSeparateEditorsInEachCopyRegardlessOfRowOrder(string usable, string? script)
    {
        const string design = """
            [{"control_name":"a","json_config":{"_$hs_change":"edit","disabled":true}},
             {"control_name":"grid","json_config":{"columnsConfig":[{"control_name":"a","prop":"x","isHide":false}]}}]
            """;
        var result = await Inspect(design, ["x"],
            [Control("b", """{"_$hs_change":"edit","disabled":false}"""),
             Control("grid", """{"columnsConfig":[{"control_name":"b","prop":"x"}]}"""),
             Control("a", """{"_$hs_change":"unrelated"}""")], [Script("edit", usable)]);
        var all = result.Pages.Single().Evidence.SelectMany(e => e.Bindings ?? []).ToArray();
        Assert.All(all, b => Assert.Equal("x", b.Field));
        var handlers = all.Where(b => b.Property == "_$hs_change").ToArray();
        Assert.Equal(["a", "b"], handlers.Select(b => b.Control));
        Assert.All(handlers, b => Assert.Equal(script, b.MatchingScriptId));
        Assert.Equal([true, false], all.Where(b => b.Property == "disabled").Select(b => b.Value.GetBoolean()));
    }

    [Theory]
    [InlineData("focused")]
    [InlineData("full")]
    public async Task FieldStatusDistinguishesSharedEditorsFromUnrelatedFieldsInEachCopy(string detailLevel)
    {
        const string design = """
            [{"control_name":"a","json_config":{"_$hs_change":"edit"}},
             {"control_name":"grid","json_config":{"columnsConfig":[
               {"control_name":"a","prop":"x","hidden":true},{"control_name":"a","prop":"y"}]}}]
            """;
        var grid = Control("grid", """{"columnsConfig":[{"control_name":"a","prop":"x"}]}""");
        var child = Control("a", """{"_$hs_change":"edit"}""");
        var result = await Inspect(design, ["x", "y", "absent"], [child, grid, child], [Script("edit", "1")],
            detailLevel: detailLevel);
        var page = Coverage(result, DyncUiAdapter.Page);
        var chart = Coverage(result, DyncUiAdapter.Chart);
        Assert.Equal("matched", page.BindingStatus!["x"]);
        Assert.Equal("inconclusive", page.BindingStatus["y"]);
        Assert.Equal("inconclusive", chart.BindingStatus!["x"]);
        Assert.Equal("no_matching_binding", chart.BindingStatus["y"]);
        foreach (var source in new[] { page, chart })
        {
            Assert.Contains("ambiguous_editor", source.Issues);
            Assert.Equal("no_matching_binding", source.BindingStatus!["absent"]);
        }
        Assert.True(result.Incomplete);
        var evidence = Assert.Single(result.Pages).Evidence;
        Assert.Equal("hidden", Assert.Single(evidence.SelectMany(e => e.Bindings ?? [])).Property);
        if (detailLevel == "full")
        {
            Assert.Equal(design, Assert.Single(evidence, e => e.Table == DyncUiAdapter.Page).Snippet);
            Assert.Equal(3, evidence.Count(e => e.Table == DyncUiAdapter.Chart));
            Assert.Contains(evidence, e => e.Table == DyncUiAdapter.Code);
        }
        else
            Assert.DoesNotContain(evidence, e => e.Table == DyncUiAdapter.Code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task FocusKeepsDisabledNameWithoutAReliableRowId(string? id)
    {
        var body = Script("edit", "1");
        body["sourceId"] = id;
        var name = Hit("name", "edit(row)");
        name["sourceId"] = id;
        name["s_name"] = "edit(row)";
        name["s_usable"] = "0";
        var result = await Inspect("""{"field":"x","disabled":"edit"}""", ["x"], scripts: [body, name]);
        var evidence = Assert.Single(result.Pages).Evidence;
        Assert.Null(Assert.Single(evidence.SelectMany(e => e.Bindings ?? [])).MatchingScriptId);
        Assert.Contains(evidence, e => e.Column == "script" && e.Labels["usable"] == "1");
        Assert.Contains(evidence, e => e.Column == "name" && e.Labels["usable"] == "0");
    }

    [Fact]
    public async Task AmbiguousOrIncompleteEditorMappingsNeverInferAField()
    {
        const string design = """
            [{"control_name":"a","json_config":{"_$hs_change":"edit"}},
             {"control_name":"grid","json_config":{"columnsConfig":[{"control_name":"a","prop":"x"},{"control_name":"a","prop":"y"}]}}]
            """;
        var grid = Control("grid", """{"columnsConfig":[{"control_name":"a","prop":"x"}]}""");
        var child = Control("a", """{"_$hs_change":"edit"}""");
        var more = Control("b", "{}");
        LowCodeRow[][] samples = [[grid, child, child], [grid, child, more], [child, grid, Control("other", "{")]];
        foreach (var rows in samples)
        {
            var result = await Inspect(design, ["x"], rows, maxRows: rows.Contains(more) ? 2 : 500);
            Assert.Empty(result.Pages.Single().Evidence.SelectMany(e => e.Bindings ?? []));
            Assert.Equal("inconclusive", Coverage(result, DyncUiAdapter.Page).BindingStatus!["x"]);
            Assert.Equal("inconclusive", Coverage(result, DyncUiAdapter.Chart).BindingStatus!["x"]);
        }
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(101, true)]
    public async Task OnlyMatchingBindingsSpendThePerConfigurationBudget(int count, bool clipped)
    {
        var json = JsonSerializer.Serialize(Enumerable.Repeat(new { key = "x", hidden = false }, count)
            .Append(new { key = "xy", hidden = false }));
        var result = await Inspect(json, ["x", "y"]);
        var design = Coverage(result, DyncUiAdapter.Page);
        Assert.Equal(clipped, design.Truncated);
        Assert.Equal(100, result.Pages.Single().Evidence.First().Bindings!.Length);
        Assert.Equal(clipped ? "inconclusive" : "no_matching_binding", design.BindingStatus!["y"]);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("clipped")]
    [InlineData("invalid_json")]
    [InlineData("unsupported_json")]
    public async Task IncompleteControlEvidenceCannotDisproveAPageBinding(string scenario)
    {
        const string json = """{"fieldName":"x","isHide":false}""";
        var control = Control("Input", scenario switch
        {
            "invalid_json" => json + "{",
            "unsupported_json" => "null",
            _ => json
        });
        if (scenario == "clipped")
            control["textUnits"] = "500000";
        var result = await Inspect(json, ["x"], scenario == "empty" ? [] : [control], hasControlJson: scenario != "missing");
        Assert.True(result.Incomplete);
        Assert.Equal("matched", Coverage(result, DyncUiAdapter.Page).BindingStatus!["x"]);
        var coverage = Coverage(result, DyncUiAdapter.Chart);
        Assert.Equal("inconclusive", coverage.BindingStatus!["x"]);
        Assert.Equal(scenario != "missing", coverage.Searched);
        Assert.Equal(scenario == "clipped", coverage.Truncated);
        Assert.All(result.Pages.Single().Evidence.Where(e => e.Table == DyncUiAdapter.Chart), e =>
        {
            Assert.Equal(scenario, e.JsonStatus);
            Assert.Null(e.Bindings);
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("full")]
    public async Task MatchingControlSurvivesTheGlobalEvidenceLimitWhenItsSourceIsRepresented(string? detailLevel)
    {
        var result = await Inspect("{}", ["x"], [Control("Other", "{}"), Control("Hit", """{"field":"x","hidden":true}""")],
            maxRows: 2, detailLevel: detailLevel);
        Assert.Equal(detailLevel == "full", result.Truncated);
        var row = result.Pages.Single().Evidence.Single(e => e.Table == DyncUiAdapter.Chart);
        Assert.Equal("Hit", Assert.Single(row.Bindings!).Control);
        Assert.Equal("matched", Coverage(result, DyncUiAdapter.Chart).BindingStatus!["x"]);
    }

    [Fact]
    public async Task FieldNamesStayLiteralAndOutOfSql()
    {
        const string field = "Cell'[%]_";
        var json = JsonSerializer.Serialize(new[] { new { field, disabled = false }, new { field = "Cell'X", disabled = true } });
        var result = await Inspect(json, [field], check: command =>
        {
            Assert.DoesNotContain(field, command.Sql);
            Assert.DoesNotContain(command.Parameters, p => field.Equals(p.Value));
        });
        var binding = Assert.Single(result.Pages.Single().Evidence.First().Bindings!);
        Assert.Equal(field, binding.Field);
        Assert.False(binding.Value.GetBoolean());
    }

    [Fact]
    public async Task InvalidFieldsFailBeforeAnyRead()
    {
        string[][] invalid = [[], [null!], [" "], ["a\nb"], [new string('a', 257)], Enumerable.Repeat("x", 33).ToArray()];
        foreach (var fields in invalid)
        {
            var analysis = new LowCodeAnalysis(new LimitOptions(), true, (_, _) => throw new InvalidOperationException());
            var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
                analysis.RunAsync(Selection(), null, 1, default, fields));
            Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
        }
    }

    private static SourceCoverage Coverage(LowCodeResult result, string table) =>
        result.Coverage.Single(c => c.Source == $"dyncui:page/{table}");

    private static PageSelection Selection() => PageSelection.Resolve(["dyncui"], null, "dyncui:page:id:p");

    private static Task<LowCodeResult> Inspect(string design, string[]? fields = null, LowCodeRow[]? controls = null,
        LowCodeRow[]? scripts = null, bool hasUsable = true, bool hasControlJson = true, int maxRows = 500,
        Action<LowCodeCommand>? check = null, string? detailLevel = null)
    {
        var analysis = new LowCodeAnalysis(new LimitOptions { MaxRows = maxRows }, true,
            (command, _) => Task.FromResult(Read(command)));
        return analysis.RunAsync(Selection(), null, 1, default, fields, detailLevel);

        List<LowCodeRow> Read(LowCodeCommand command)
        {
            check?.Invoke(command);
            var sql = command.Sql;
            if (sql.Contains("sys.tables"))
            {
                var tables = new Dictionary<string, string>
                {
                    [DyncUiAdapter.Page] = "id app_code page_name usable version json_config",
                    [DyncUiAdapter.Chart] = "id dync_ui_id control_name version" + (hasControlJson ? " json_config" : ""),
                    [DyncUiAdapter.Code] = "id app_code page_name name script" + (hasUsable ? " usable" : ""),
                    [DyncUiAdapter.Event] = "id dync_ui_id sql_text sql_name sql_event usable",
                    [LowCodeSql.Menu] = "id menu_code menu_name menu_route"
                };
                return tables.SelectMany(t => t.Value.Split(' ').Select(c => new LowCodeRow
                    { ["tableName"] = t.Key, ["columnName"] = c })).ToList();
            }
            if (sql.Contains("=@key"))
                return [new() { ["pageId"] = "p", ["p_page_name"] = "Demo", ["p_version"] = "7" }];
            if (sql.Contains($"[{DyncUiAdapter.Event}]") || sql.Contains($"[{LowCodeSql.Menu}]"))
                return [];
            if (sql.Contains($"[{DyncUiAdapter.Code}]"))
            {
                Assert.Contains("s.[app_code]=p.[app_code] AND s.[page_name]=p.[page_name]", sql);
                Assert.Equal(hasUsable, sql.Contains("s.[usable]"));
                Assert.Equal(hasUsable, sql.Contains("[s_usable]"));
                LowCodeAnalysisTests.ParseSql(sql);
                return [.. scripts ?? []];
            }
            if (sql.Contains($"[{DyncUiAdapter.Chart}]"))
            {
                Assert.True(hasControlJson);
                return [.. controls ?? []];
            }
            Assert.Equal(1_048_576, command.Parameters.Single(p => p.ParameterName == "@width").Value);
            return [Hit("json_config", design)];
        }
    }

    private static LowCodeRow Hit(string column, string value) => new()
    {
        ["pageId"] = "p", ["sourceColumn"] = column, ["snippet"] = value, ["snippetStart"] = "1",
        ["textUnits"] = value.Length.ToString(CultureInfo.InvariantCulture)
    };

    private static LowCodeRow Control(string name, string json)
    {
        var row = Hit("json_config", json);
        row["s_control_name"] = name;
        row["s_version"] = "2";
        return row;
    }

    private static LowCodeRow Script(string name, string? usable)
    {
        var row = Hit("script", "throw new Error('inert test text')");
        row["sourceId"] = "id-" + name;
        row["s_name"] = name + "(row)";
        row["s_usable"] = usable;
        return row;
    }
}
