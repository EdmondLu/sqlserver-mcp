using System.Globalization;
using System.Text.Json;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Extensions.LowCode;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Tests;

public sealed class LowCodeAnalysisTests
{
    private static readonly string[] Both = ["dep", "dyncui"];

    [Fact]
    public async Task MenuResolvingToDepExplainsHowToRetryWithoutFocus()
    {
        var analysis = new LowCodeAnalysis(new ExecutionLimits(new LimitOptions()), true, (command, _) =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Task.FromResult(Schema(("sm_menu", "menu_name menu_param"), ("pb_web_query", "id query_no")));
            if (command.Sql.Contains("@menu"))
                return Task.FromResult<List<LowCodeRow>>([new() { ["menu_name"] = "Sample", ["menu_param"] = "queryNo=17" }]);
            Assert.Contains("dbo.[pb_web_query]", command.Sql);
            return Task.FromResult<List<LowCodeRow>>([new() { ["pageId"] = "F", ["p_query_no"] = "17" }]);
        });
        var selection = PageSelection.Resolve(Both, null, "menu:Sample");
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            analysis.RunAsync(selection, null, 1, default, ["amount"], "focused"));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
        Assert.Contains("resolved page", error.Message);
        Assert.Contains("omit fields and detailLevel", error.Hint);
        Assert.Contains("full", error.Hint);
    }

    [Fact]
    public void OptionalEvidenceOmitsOnlyNullsAndKeepsZeroFalseAndEmptyValues()
    {
        var evidence = new LowCodeEvidence("Config", "body", "id", "7", new() { ["usable"] = "0" },
            "direct", "Config", null, null, null, 1, 0, "", false, null, null, null);
        var item = JsonSerializer.SerializeToElement(evidence, JsonResponse.Options);
        foreach (var key in new[] { "via", "matchedTerm", "matchStart", "jsonStatus", "bindings", "approval" })
            Assert.False(item.TryGetProperty(key, out _));
        Assert.False(item.GetProperty("snippetTruncated").GetBoolean());
        Assert.Equal(0, item.GetProperty("textLengthUtf16").GetInt32());
        Assert.Equal("0", item.GetProperty("labels").GetProperty("usable").GetString());

        var detailed = evidence with
        {
            JsonStatus = "parsed", Bindings = [], Approval = new("parsed", []),
            MatchedTerm = "Keyword", MatchStart = 1, Via = new("dbo", "Source", "Target")
        };
        var present = JsonSerializer.SerializeToElement(detailed, JsonResponse.Options);
        Assert.Equal(0, present.GetProperty("bindings").GetArrayLength());
        Assert.Equal("parsed", present.GetProperty("approval").GetProperty("status").GetString());
        Assert.Equal("parsed", present.GetProperty("jsonStatus").GetString());
        Assert.Equal("Keyword", present.GetProperty("matchedTerm").GetString());
        Assert.Equal(1, present.GetProperty("matchStart").GetInt32());
        Assert.Equal("Source", present.GetProperty("via").GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("dep:query:101", null, "dep", "query", "101")]
    [InlineData("dep:form:id:abc", "DEP", "dep", "form", "abc")]
    [InlineData("dyncui:page:id:9007199254740999", null, "dyncui", "page", "9007199254740999")]
    [InlineData("dyncui:Widget", null, "dyncui", "page", "Widget")]
    [InlineData("Demo.Widget", "dyncui", "dyncui", "page", "Demo.Widget")]
    public void SelectionUsesOnlyTheRequestedPageType(string pageRef, string? framework, string expectedFramework,
        string kind, string key)
    {
        var selection = PageSelection.Resolve(Both, framework, pageRef);
        var page = Assert.Single(selection.Types);
        Assert.Equal(expectedFramework, page.Framework);
        Assert.Equal(kind, page.Kind);
        Assert.Equal(key, selection.Key);
        Assert.Equal(pageRef.Contains(":id:", StringComparison.Ordinal), selection.ById);
    }

    [Fact]
    public void SelectionRejectsDisabledConflictingOrEmptyReferencesBeforeReading()
    {
        Assert.Throws<SqlMcpException>(() => PageSelection.Resolve([], null));
        Assert.Throws<SqlMcpException>(() => PageSelection.Resolve(["dep"], null, "dyncui:Widget"));
        Assert.Throws<SqlMcpException>(() => PageSelection.Resolve(Both, "dep", "dyncui:Widget"));
        Assert.Throws<SqlMcpException>(() => PageSelection.Resolve(Both, "other"));
        Assert.Throws<SqlMcpException>(() => PageSelection.Resolve(Both, null, "menu: "));
        Assert.Throws<SqlMcpException>(() => PageSelection.Resolve(Both, null, "dep:form:id:"));
    }

    [Fact]
    public async Task ReverseTraceReturnsReusableKeysIndependentFrameworksAndSeveralExactMenus()
    {
        var metadata = Schema(
            ("pb_web_query", "id query_no query_name version_number usable"),
            ("pb_web_query_item", "id query_id sql_script count_sql_script usable"),
            ("pb_web_query_item_field", "id query_item_id field_name field_caption usable"),
            ("pbWebDyncUI", "id page_name app_code usable json_config"),
            ("sm_menu", "id menu_name menu_route menu_code menu_params"));
        var sql = new List<string>();
        const string dynId = "9007199254740999";
        var result = await Run(PageSelection.Resolve(Both, null), "sample_field", command =>
        {
            sql.Add(command.Sql);
            if (command.Sql.Contains("sys.tables")) return metadata;
            if (command.Sql.Contains("sys.sql_expression_dependencies"))
                return [new() { ["schemaName"] = "dbo", ["moduleName"] = "SampleView", ["targetName"] = "dbo.Sample" }];
            if (command.Sql.Contains("[pb_web_query_item_field]"))
            {
                Assert.Contains("s.[query_item_id]=i.[id]", command.Sql);
                Assert.Contains("i.[usable]", command.Sql);
                var row = Hit("q", "field_name", "sample_field");
                row["p_query_no"] = "42";
                row["p_version_number"] = "7";
                row["s_usable"] = "0";
                row["s_item_usable"] = "1";
                return [row];
            }
            if (command.Sql.Contains("[pb_web_query_item]"))
            {
                Assert.Contains(command.Parameters, p => p.ParameterName == "@m0" && (string)p.Value == "SampleView");
                var row = Hit("q", "sql_script", "from SampleView");
                row["p_query_no"] = "42";
                row["p_version_number"] = "7";
                row["termIndex"] = "1";
                return [row];
            }
            if (command.Sql.Contains("[pbWebDyncUI]"))
            {
                var row = Hit(dynId, "json_config", "sample_field");
                row["p_page_name"] = "Widget";
                row["p_app_code"] = "Demo";
                row["matchStart"] = "6204";
                row["snippetStart"] = "6204";
                row["textUnits"] = "8000";
                return [row];
            }
            if (command.Sql.Contains("[sm_menu]"))
                return [
                    new() { ["id"] = "1", ["menu_params"] = """{"queryNo":42}""" },
                    new() { ["id"] = "2", ["menu_route"] = "/search?queryNo=42&mode=full" },
                    new() { ["id"] = "3", ["menu_route"] = "/search?queryNo=420" },
                    new() { ["id"] = "4", ["menu_params"] = """{"formNo":42}""" },
                    new() { ["id"] = "5", ["menu_route"] = "/DyncUI/Single/Demo/Widget_uuid_00000000-0000-0000-0000-000000000001" },
                    new() { ["id"] = "6", ["menu_route"] = "/DyncUI/Single/Other/Widget" }
                ];
            return [];
        });
        Assert.Equal(2, result.Pages.Length);
        var query = result.Pages.Single(p => p.Framework == "dep");
        Assert.Equal("dep:query:id:q", query.PageRef);
        Assert.Equal("7", query.Labels["version_number"]);
        Assert.Equal(["1", "2"], query.Menus.Select(m => m.Id));
        Assert.Equal("0", query.Evidence.Single(e => e.Relationship == "direct").Labels["usable"]);
        Assert.Equal("SampleView", query.Evidence.Single(e => e.Relationship == "indirect").Via?.Name);
        var dyn = result.Pages.Single(p => p.Framework == "dyncui");
        Assert.Equal("5", Assert.Single(dyn.Menus).Id);
        Assert.Equal(6204, Assert.Single(dyn.Evidence).MatchStart);
        Assert.True(result.SnippetsTruncated);
        Assert.True(result.Incomplete);
        Assert.Contains(sql, s => s.Contains("CHARINDEX(n.needle,v.body)"));

        foreach (var page in result.Pages)
        {
            var selection = PageSelection.Resolve(Both, null, page.PageRef);
            var roundTrip = await Run(selection, null, command =>
            {
                var other = page.Framework == "dep" ? "pbWebDyncUI" : "pb_web_query";
                Assert.DoesNotContain(other, command.Sql);
                Assert.DoesNotContain(command.Parameters, p => other.Equals(p.Value));
                Assert.DoesNotContain("sys.sql_expression_dependencies", command.Sql);
                if (command.Sql.Contains("sys.tables")) return metadata;
                if (command.Sql.Contains("=@key"))
                {
                    Assert.Contains(command.Parameters, p => p.ParameterName == "@key" && page.Id.Equals(p.Value));
                    Assert.DoesNotContain(" OR ", command.Sql);
                    return [new() { ["pageId"] = page.Id }];
                }
                return [];
            });
            Assert.Equal("resolved", roundTrip.Status);
            Assert.Equal(page.PageRef, roundTrip.PageRef);
        }
    }

    [Fact]
    public async Task EmptyFormScriptStillChecksTheLinkedBillType()
    {
        var result = await Run(PageSelection.Resolve(Both, null, "dep:form:110"), null, command =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Schema(("pb_web_form", "id no name version_number usable bill_type_no list_sql"),
                    ("pbBillType", "sBillTypeNo sAuditFinishEvent"));
            if (command.Sql.Contains("=@key")) return [new() { ["pageId"] = "a", ["p_no"] = "110" }];
            if (!command.Sql.Contains("[pbBillType]")) return [];
            Assert.Contains("p.[bill_type_no]", command.Sql);
            Assert.Contains("s.[sBillTypeNo]", command.Sql);
            return [Hit("a", "sAuditFinishEvent", "EXEC dbo.ExampleStepOne; EXEC dbo.ExampleStepTwo;")];
        });
        var evidence = Assert.Single(Assert.Single(result.Pages).Evidence);
        Assert.Equal("indirect", evidence.Relationship);
        Assert.Contains("ExampleStepTwo", evidence.Snippet);
        Assert.Equal(["dbo.ExampleStepOne", "dbo.ExampleStepTwo"], evidence.Approval!.StaticCalls.Select(c => c.Name));
        Assert.Contains(result.Coverage, c => c.Source.EndsWith("/pb_web_form") && c.Rows == 0 && c.Searched);
        Assert.Contains(result.Coverage, c => c.Missing.Contains("pb_web_form.after_audit_sql"));
    }

    [Fact]
    public async Task MappingLimitFlagsOnlyTheAffectedBillSourceAndPreservesCalls()
    {
        var script = "EXEC dbo.ApplyBatch " + string.Join(",", Enumerable.Repeat("@p", 65)) + ";";
        var result = await Run(PageSelection.Resolve(Both, null, "dep:form:110"), null, command =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Schema(("pb_web_form", "id no name version_number usable bill_type_no list_sql"),
                    ("pbBillType", "sBillTypeNo sAuditFinishEvent"));
            if (command.Sql.Contains("=@key")) return [new() { ["pageId"] = "a", ["p_no"] = "110" }];
            return command.Sql.Contains("[pbBillType]") ? [Hit("a", "sAuditFinishEvent", script)] : [];
        });
        var approval = Assert.Single(Assert.Single(result.Pages).Evidence).Approval!;
        Assert.Equal("dbo.ApplyBatch", Assert.Single(approval.StaticCalls).Name);
        Assert.Equal(64, approval.Mappings.Arguments.Length);
        Assert.True(result.Truncated);
        Assert.True(result.Incomplete);
        var clipped = Assert.Single(result.Coverage, c => c.Truncated);
        Assert.EndsWith("/pbBillType", clipped.Source);
        Assert.Contains("approval_mappings_clipped", clipped.Issues);
    }

    [Fact]
    public void LongApprovalIncludesOnlyStaticCallsAndRejectsPartialParses()
    {
        var script = $"-- EXEC dbo.NotCalled; {new string('x', 6000)}\nEXEC dbo.FirstStep;\n" +
                     "EXEC(N'EXEC dbo.DynamicStep;');\nEXEC [dbo].[SecondStep];";
        var parsed = DepAdapter.InspectApproval(script, false);
        Assert.Equal("parsed", parsed.Status);
        Assert.Equal([new ProcedureCall("dbo.FirstStep", 2), new ProcedureCall("dbo.SecondStep", 4)], parsed.StaticCalls);
        Assert.Equal("clipped", DepAdapter.InspectApproval(script, true).Status);
        var template = DepAdapter.InspectApproval("EXEC dbo.FirstStep; SELECT {placeholder}", false);
        Assert.Equal("unparsed", template.Status);
        Assert.Empty(template.StaticCalls);
    }

    [Fact]
    public async Task DyncUiKeepsDesignRuntimeMethodAndEventSeparate()
    {
        const string design = """[{"control_name":"Grid","json_config":{"columnsConfig":[{"field":"count","isHide":false,"isDisabled":"lockCount"}]}}]""";
        var result = await Run(PageSelection.Resolve(Both, null, "dyncui:Widget"), null, command =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Schema(("pbWebDyncUI", "id page_name app_code usable json_config"),
                    ("pbWebChartConfig", "id page_name app_code json_config version control_name"),
                    ("pbWebDyncCode", "id app_code page_name script name"),
                    ("pbWebDyncUISql", "id dync_ui_id sql_name sql_text sql_event usable"));
            if (command.Sql.Contains("=@key")) return [new() { ["pageId"] = "99", ["p_page_name"] = "Widget" }];
            if (command.Sql.Contains("[pbWebChartConfig]"))
            {
                var row = Hit("99", "json_config", """{"disabled":false}""");
                row["s_control_name"] = "Input";
                row["s_version"] = "2";
                return [row];
            }
            if (command.Sql.Contains("[pbWebDyncCode]"))
            {
                Assert.Contains("s.[app_code]=p.[app_code] AND s.[page_name]=p.[page_name]", command.Sql);
                var row = Hit("99", "script", "return row.mode === 'auto' && row.state > 0");
                row["s_name"] = "lockCount(row)";
                row["sourceId"] = "script1";
                return [row];
            }
            if (command.Sql.Contains("[pbWebDyncUISql]"))
            {
                Assert.Contains("s.[dync_ui_id]=p.[id]", command.Sql);
                var row = Hit("99", "sql_text", "SELECT 1");
                row["s_sql_event"] = "AfterSave";
                return [row];
            }
            return [Hit("99", "json_config", design)];
        });
        var evidence = Assert.Single(result.Pages).Evidence;
        Assert.Equal(4, evidence.Count);
        var method = evidence[0].Bindings!.Single(x => x.Property == "isDisabled");
        Assert.Equal("lockCount", method.Value.GetString());
        Assert.Equal("script1", method.MatchingScriptId);
        Assert.Equal("Grid", method.Control);
        Assert.Equal("count", method.Field);
        Assert.False(Assert.Single(evidence[1].Bindings!).Value.GetBoolean());
        Assert.Equal("2", evidence[1].Labels["version"]);
        Assert.Equal("lockCount(row)", evidence[2].Labels["name"]);
        Assert.Equal("AfterSave", evidence[3].Labels["sql_event"]);
    }

    [Fact]
    public async Task CoverageSeparatesMissingSourcesTimeoutBadJsonAndClipping()
    {
        var result = await Run(PageSelection.Resolve(Both, null, "dyncui:Widget"), null, command =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Schema(("pbWebDyncUI", "id page_name app_code usable json_config"),
                    ("pbWebChartConfig", "id dync_ui_id json_config"), ("pbWebDyncCode", "page_name script"),
                    ("pbWebDyncUISql", "dync_ui_id sql_text"));
            if (command.Sql.Contains("=@key")) return [new() { ["pageId"] = "7" }];
            Assert.DoesNotContain("[pbWebDyncCode]", command.Sql);
            if (command.Sql.Contains("[pbWebDyncUISql]")) throw new SqlMcpException(ErrorCodes.SqlTimeout, "timeout");
            if (command.Sql.Contains("[pbWebChartConfig]")) return [Hit("7", "json_config", "{")];
            var row = Hit("7", "json_config", "{");
            row["textUnits"] = "10000000";
            return [row];
        });
        Assert.True(result.Incomplete);
        Assert.True(result.Truncated);
        Assert.Contains(result.Coverage, c => c.Issues.Contains(ErrorCodes.SqlTimeout));
        Assert.Contains(result.Coverage, c => c.Source.EndsWith("/pbWebDyncCode") && !c.Searched);
        Assert.Equal(["clipped", "invalid_json"], result.Pages.Single().Evidence.Select(e => e.JsonStatus));
    }

    [Fact]
    public async Task AmbiguousKeysReturnCandidatesWithoutProbingChildren()
    {
        var result = await Run(PageSelection.Resolve(["dep"], null, "110"), null, command =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Schema(("pb_web_form", "id no name"), ("pb_web_query", "id query_no query_name"));
            Assert.Contains("=@key", command.Sql);
            return [new() { ["pageId"] = "7" }];
        });
        Assert.Equal("ambiguous", result.Status);
        Assert.Equal(["dep:form:id:7", "dep:query:id:7"], result.Pages.Select(p => p.PageRef));
        Assert.Null(result.PageRef);
    }

    [Fact]
    public async Task TraceTruncatesAfterGroupingAndDoesNotEscalateOrSkipTheSecondFramework()
    {
        var readSecond = false;
        var result = await Run(PageSelection.Resolve(Both, null), "count", command =>
        {
            Assert.DoesNotContain("sys.sql_expression_dependencies", command.Sql);
            if (command.Sql.Contains("sys.tables"))
                return Schema(("pb_web_form", "id list_sql"), ("pbWebDyncUI", "id json_config"));
            if (command.Sql.Contains("[pbWebDyncUI]"))
            {
                readSecond = true;
                return [Hit("c", "json_config", "count")];
            }
            return [Hit("a", "list_sql", "count"), Hit("b", "list_sql", "count")];
        }, limit: 2, definitions: false);
        Assert.True(readSecond);
        Assert.Equal(["dep", "dyncui"], result.Pages.Select(p => p.Framework));
        Assert.True(result.Truncated);
        Assert.Contains(result.Coverage, c => c.Issues.Contains("VIEW DEFINITION not granted"));
    }

    [Fact]
    public async Task EvidenceBudgetKeepsApprovalAndDoesNotInferBillTypeFromPageNumber()
    {
        var selection = PageSelection.Resolve(Both, null, "dep:form:id:F");
        foreach (var hasKey in new[] { true, false })
        {
            var result = await Run(selection, null, command =>
            {
                if (command.Sql.Contains("sys.tables"))
                    return Schema(("pb_web_form", "id no name usable version_number main_sql list_sql" +
                            (hasKey ? " bill_type_no" : "")), ("pbBillType", "sBillTypeNo sAuditFinishEvent"));
                if (command.Sql.Contains("=@key")) return [new() { ["pageId"] = "F" }];
                if (command.Sql.Contains("[pbBillType]"))
                {
                    Assert.True(hasKey);
                    return [Hit("F", "sAuditFinishEvent", "EXEC dbo.Example;")];
                }
                return [Hit("F", "list_sql", "SELECT 1"), Hit("F", "main_sql", "SELECT 2")];
            }, maxRows: 2);
            var evidence = Assert.Single(result.Pages).Evidence;
            Assert.Equal(2, evidence.Count);
            Assert.Equal(hasKey, result.Truncated);
            Assert.Equal(hasKey, evidence.Any(e => e.Table == DepAdapter.Bill));
            Assert.Equal(hasKey, result.Coverage.Single(c => c.Source.EndsWith("/pbBillType")).Searched);
        }
    }

    [Fact]
    public async Task InspectionParsesBindingsBeyondSnippetAndDoesNotGuessOverloadedMethod()
    {
        var json = $$"""{"description":"{{{new string('x', 6000)}}}","columnsConfig":[{"prop":"amount","isDisabled":"check"}]}""";
        var result = await Run(PageSelection.Resolve(["dyncui"], null, "Editor"), null, command =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Schema(("pbWebDyncUI", "id app_code page_name json_config usable"),
                    ("pbWebDyncCode", "id app_code page_name name script"));
            if (command.Sql.Contains("=@key")) return [new() { ["pageId"] = "p" }];
            if (!command.Sql.Contains("[pbWebDyncCode]")) return [Hit("p", "json_config", json)];
            var a = Hit("p", "script", "return true");
            a["sourceId"] = "1";
            a["s_name"] = "check(row)";
            var b = Hit("p", "script", "return false");
            b["sourceId"] = "2";
            b["s_name"] = "check()";
            return [a, b];
        });
        var config = result.Pages.Single().Evidence.Single(e => e.Table == DyncUiAdapter.Page);
        Assert.True(config.SnippetTruncated);
        Assert.Equal(json.Length, config.TextLengthUtf16);
        var binding = Assert.Single(config.Bindings!);
        Assert.Equal("amount", binding.Field);
        Assert.Null(binding.MatchingScriptId);
    }

    [Theory]
    [InlineData("M'01", "menu_code", "menu_params", "{\"formNo\":17}", "pb_web_form", "no", "form")]
    [InlineData("Sample", "menu_name", "menu_param", "queryNo=17", "pb_web_query", "query_no", "query")]
    [InlineData("/browse", "menu_route", "menu_route", "/browse?queryNo=17&extra=1", "pb_web_query", "query_no", "query")]
    public async Task MenuMatchesAvailableColumnsAndOnlyUsesTheNumber(string key, string selector, string args,
        string raw, string table, string column, string kind)
    {
        var result = await Run(PageSelection.Resolve(Both, null, $"menu:{key}"), null, command =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Schema(("sm_menu", $"{selector} {args}"), (table, $"id {column}"));
            if (command.Sql.Contains("@menu"))
            {
                Assert.Contains($"m.[{selector}]", command.Sql);
                Assert.DoesNotContain(key, command.Sql);
                Assert.Contains(command.Parameters, p => p.ParameterName == "@menu" && key.Equals(p.Value));
                return [new() { [selector] = key, [args] = raw }];
            }
            if (command.Sql.Contains("[sm_menu]")) return [];
            Assert.Contains($"dbo.[{table}]", command.Sql);
            Assert.Contains($"p.[{column}])=@key", command.Sql);
            Assert.DoesNotContain("p.[id])=@key", command.Sql);
            Assert.DoesNotContain(" OR ", command.Sql);
            Assert.Contains(command.Parameters, p => p.ParameterName == "@key" && "17".Equals(p.Value));
            return [new() { ["pageId"] = "F", ["p_" + column] = "17" }];
        });
        Assert.Equal("resolved", result.Status);
        Assert.Equal($"dep:{kind}:id:F", result.PageRef);
        Assert.Equal(kind + "No", Assert.Single(Assert.Single(result.Pages).Menus).MatchedBy);
        Assert.Equal("17", Assert.Single(Assert.Single(result.MenuCandidates!).Targets).Key);
    }

    [Fact]
    public async Task DynamicMenuUsesExactApplicationAndPageThenReadsOnlyItsEvidence()
    {
        const string path = "/DyncUI/Single/Demo/Widget_uuid_00000000-0000-0000-0000-000000000001";
        var result = await Run(PageSelection.Resolve(Both, null, "menu:" + path), null, command =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Schema(("sm_menu", "id menu_name menu_route menu_code"), ("pb_web_form", "id no main_sql"),
                    ("pbWebDyncUI", "id app_code page_name json_config usable"));
            if (command.Sql.Contains("@menu"))
                return [new() { ["id"] = "m", ["menu_route"] = path }];
            if (command.Sql.Contains("[sm_menu]")) return [];
            Assert.DoesNotContain("[pb_web_form]", command.Sql);
            Assert.Contains("dbo.[pbWebDyncUI]", command.Sql);
            if (command.Sql.Contains("=@key"))
            {
                Assert.Contains("p.[page_name])=@key AND p.[app_code]=@app", command.Sql);
                Assert.Contains(command.Parameters, p => p.ParameterName == "@key" && "Widget".Equals(p.Value));
                Assert.Contains(command.Parameters, p => p.ParameterName == "@app" && "Demo".Equals(p.Value));
                return [new() { ["pageId"] = "8", ["p_app_code"] = "Demo", ["p_page_name"] = "Widget" }];
            }
            Assert.Contains(command.Parameters, p => p.ParameterName == "@id" && "8".Equals(p.Value));
            return [Hit("8", "json_config", "{}")];
        });
        Assert.Equal("dyncui:page:id:8", result.PageRef);
        Assert.Equal("parsed", Assert.Single(result.Pages[0].Evidence).JsonStatus);
        Assert.Equal("m", Assert.Single(result.Pages[0].Menus).Id);
    }

    [Theory]
    [InlineData("formNo=10", "resolved", 1)]
    [InlineData("queryNo=10", "ambiguous", 2)]
    [InlineData("{bad", "inconclusive", 1)]
    [InlineData("unrelated=10", "inconclusive", 1)]
    public async Task MenuKeepsAllCandidatesAndOnlyResolvesOneDistinctPage(string other, string status, int pages)
    {
        var lookups = 0;
        var result = await Run(PageSelection.Resolve(Both, null, "menu:Example"), null, command =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Schema(("sm_menu", "menu_name id menu_params"), ("pb_web_form", "id no"),
                    ("pb_web_query", "id query_no"));
            if (command.Sql.Contains("@menu"))
                return [
                    new() { ["id"] = "a", ["menu_name"] = "Example", ["menu_params"] = "formNo=10" },
                    new() { ["id"] = "b", ["menu_name"] = "Example", ["menu_params"] = other }
                ];
            if (command.Sql.Contains("[sm_menu]")) return [];
            Assert.Contains("=@key", command.Sql);
            lookups++;
            return [new() { ["pageId"] = "10", ["p_no"] = "10" }];
        });
        Assert.Equal(status, result.Status);
        Assert.Equal(pages, lookups);
        Assert.Equal(pages, result.Pages.Length);
        Assert.Equal(2, result.MenuCandidates!.Length);
        if (status == "resolved")
            Assert.Equal(2, result.Pages[0].Menus.Count);
        else
            Assert.Null(result.PageRef);
    }

    [Theory]
    [InlineData("both", "ambiguous", 2)]
    [InlineData("dep", "resolved", 1)]
    [InlineData("dyncui", "resolved", 1)]
    public async Task UnprefixedPageKeyResolvesAcrossAvailableRoots(string available, string status, int count)
    {
        var selection = PageSelection.Resolve(Both, null, "Widget");
        var result = await Run(selection, null, command =>
        {
            if (command.Sql.Contains("sys.tables"))
            {
                var schema = new List<LowCodeRow>();
                if (available != "dyncui") schema.AddRange(Schema(("pb_web_form", "id no name main_sql")));
                if (available != "dep") schema.AddRange(Schema(("pbWebDyncUI", "id app_code page_name json_config")));
                return schema;
            }
            if (command.Sql.Contains("=@key"))
                return [new() { ["pageId"] = "1" }];
            Assert.NotEqual("both", available);
            Assert.Contains(available == "dep" ? "[pb_web_form]" : "[pbWebDyncUI]", command.Sql);
            return [];
        });
        Assert.Equal(count, result.Pages.Length);
        Assert.Equal(status, result.Status);
        Assert.True(result.Incomplete);
        if (count == 1)
            Assert.StartsWith(available + ":", result.PageRef);
        else
            Assert.Null(result.PageRef);
    }

    [Theory]
    [InlineData("absent", "inconclusive")]
    [InlineData("empty", "not_found")]
    [InlineData("disabled", "inconclusive")]
    [InlineData("unrecognized", "inconclusive")]
    [InlineData("truncated", "ambiguous")]
    public async Task MenuFailureNeverGuessesOrReadsUnselectedSources(string scenario, string status)
    {
        var result = await Run(PageSelection.Resolve(Both, "dep", "menu:Missing"), null, command =>
        {
            if (command.Sql.Contains("sys.tables"))
                return scenario == "absent" ? [] : Schema(("sm_menu", "id menu_code menu_name menu_route menu_params"),
                    ("pb_web_form", "id no main_sql"));
            if (command.Sql.Contains("=@key")) return [new() { ["pageId"] = "a" }];
            Assert.Contains("@menu", command.Sql);
            return scenario switch
            {
                "empty" => [],
                "disabled" => [new() { ["menu_route"] = "/DyncUI/Single/Demo/Widget" }],
                "truncated" => [new() { ["menu_params"] = "formNo=10" }, new() { ["menu_params"] = "formNo=11" }],
                _ => [new() { ["menu_name"] = "Missing" }]
            };
        }, maxRows: 1);
        Assert.Equal(status, result.Status);
        Assert.Null(result.PageRef);
        Assert.Equal(scenario == "truncated", result.Truncated);
    }

    [Fact]
    public async Task MissingTablesAreInconclusiveAndCancellationPropagates()
    {
        var selection = PageSelection.Resolve(Both, null, "dep:query:110");
        var missing = await Run(selection, null, _ => []);
        Assert.Equal("inconclusive", missing.Status);
        Assert.Empty(missing.Pages);
        Assert.Contains("pb_web_query", Assert.Single(missing.Coverage).Missing);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Run(selection, null, _ => throw new OperationCanceledException()));
    }

    [Fact]
    public async Task ReverseMenuIncludesEscapedPageNameAndChecksDecodedApplication()
    {
        var name = new string('例', 80) + " /sample";
        var encoded = Uri.EscapeDataString(name);
        var result = await Run(PageSelection.Resolve(["dyncui"], null, "dyncui:page:id:p"), null, command =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Schema(("pbWebDyncUI", "id app_code page_name usable"), ("sm_menu", "id menu_route"));
            if (command.Sql.Contains("=@key"))
                return [new() { ["pageId"] = "p", ["p_app_code"] = "Test App", ["p_page_name"] = name }];
            Assert.DoesNotContain(encoded, command.Sql);
            Assert.Contains(command.Parameters, p => encoded.Equals(p.Value) && (p.Size == -1 || p.Size >= encoded.Length));
            return [
                new() { ["id"] = "wrong", ["menu_route"] = $"/DyncUI/Single/Other/{encoded}" },
                new() { ["id"] = "right", ["menu_route"] = $"/DyncUI/Single/Test%20App/{encoded}?view=1" }
            ];
        });
        Assert.Equal("right", Assert.Single(Assert.Single(result.Pages).Menus).Id);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task ReverseMenuAppliesBudgetToExactTargetsAcrossCandidatePages(int maxRows, bool truncated)
    {
        var candidates = Enumerable.Range(10, 600).Select(i =>
            new LowCodeRow { ["menu_params"] = $"queryNo=1{i}" }).ToList();
        candidates.Add(new() { ["menu_params"] = "formNo=1" });
        candidates.Add(new() { ["id"] = "a", ["menu_params"] = """{"queryNo":1}""" });
        candidates.Add(new() { ["id"] = "b", ["menu_params"] = "queryNo=1&other=2" });
        var result = await Run(PageSelection.Resolve(["dep"], null, "dep:query:id:q"), null, command =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Schema(("pb_web_query", "id query_no"), ("sm_menu", "id menu_params"));
            if (command.Sql.Contains("=@key")) return [new() { ["pageId"] = "q", ["p_query_no"] = "1" }];
            Assert.Contains("OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY", command.Sql);
            var take = (int)command.Parameters.Single(p => p.ParameterName == "@take").Value;
            var skip = (int)command.Parameters.Single(p => p.ParameterName == "@skip").Value;
            return candidates.Skip(skip).Take(take).ToList();
        }, maxRows: maxRows);
        Assert.Equal(maxRows, Assert.Single(result.Pages).Menus.Count);
        Assert.Equal(truncated, result.Truncated);
        Assert.Equal(maxRows, result.Coverage.Single(c => c.Source == "sm_menu").Rows);
    }

    [Fact]
    public async Task BroadMenuPrefilterStopsAndReportsUnsearchedCandidates()
    {
        var reads = 0;
        var result = await Run(PageSelection.Resolve(["dep"], null, "dep:query:id:q"), null, command =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Schema(("pb_web_query", "id query_no"), ("sm_menu", "menu_route"));
            if (command.Sql.Contains("=@key")) return [new() { ["pageId"] = "q", ["p_query_no"] = "1" }];
            Assert.InRange(++reads, 1, 32);
            var take = (int)command.Parameters.Single(p => p.ParameterName == "@take").Value;
            return Enumerable.Repeat(new LowCodeRow { ["menu_route"] = "/search?queryNo=12" }, take).ToList();
        });
        Assert.Empty(Assert.Single(result.Pages).Menus);
        Assert.True(result.Truncated);
        Assert.Equal("truncated", result.Coverage.Single(c => c.Source == "sm_menu").Status);
    }

    [Fact]
    public async Task CancellationDuringLastMenuReadPropagatesEvenOnAnEmptyBatch()
    {
        using var cancel = new CancellationTokenSource();
        var analysis = new LowCodeAnalysis(new ExecutionLimits(new LimitOptions()), true, (command, _) =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Task.FromResult(Schema(("pb_web_query", "id query_no"), ("sm_menu", "id menu_route")));
            if (command.Sql.Contains("=@key"))
                return Task.FromResult<List<LowCodeRow>>([new() { ["pageId"] = "q", ["p_query_no"] = "1" }]);
            cancel.Cancel();
            return Task.FromResult<List<LowCodeRow>>([]);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            analysis.RunAsync(PageSelection.Resolve(["dep"], null, "dep:query:id:q"), null, 1, cancel.Token));
    }

    [Fact]
    public void DependencyLimitCountsModulesAcrossDifferentMatchingTargets()
    {
        var command = LowCodeSql.Dependencies("sample");
        ParseSql(command.Sql);
        Assert.Matches(@"GROUP BY s\.name, m\.name\s+ORDER BY", command.Sql);
        Assert.Contains("MIN(", command.Sql);
        Assert.Equal(LowCodeSql.ModuleLimit + 1, command.Parameters.Single(p => p.ParameterName == "@take").Value);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ClippingScriptRowsNeverMakesAnOverloadUnique(int maxRows)
    {
        var result = await Run(PageSelection.Resolve(["dyncui"], null, "Editor"), null, command =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Schema(("pbWebDyncUI", "id app_code page_name json_config usable"),
                    ("pbWebChartConfig", "id dync_ui_id json_config control_name version"),
                    ("pbWebDyncCode", "id dync_ui_id name script"));
            if (command.Sql.Contains("=@key")) return [new() { ["pageId"] = "p" }];
            if (command.Sql.Contains("[pbWebChartConfig]")) return maxRows == 2 ? [] : [Hit("p", "json_config", "{}")];
            if (!command.Sql.Contains("[pbWebDyncCode]")) return [Hit("p", "json_config", """{"disabled":"check"}""")];
            return new[] { "check(row)", "other()", "check()" }.Select(name =>
            {
                var hit = Hit("p", "script", "return true");
                hit["s_name"] = name;
                hit["sourceId"] = name;
                return hit;
            }).ToList();
        }, maxRows: maxRows);
        Assert.True(result.Truncated);
        var binding = Assert.Single(result.Pages.Single().Evidence.First().Bindings!);
        Assert.Null(binding.MatchingScriptId);
    }

    [Theory]
    [InlineData(245)]
    [InlineData(468)]
    [InlineData(8169)]
    [InlineData(229)]
    [InlineData(297)]
    public async Task UnavailableOptionalSourceKeepsOtherEvidence(int number)
    {
        var result = await Run(PageSelection.Resolve(["dyncui"], null, "Editor"), null, command =>
        {
            if (command.Sql.Contains("sys.tables"))
                return Schema(("pbWebDyncUI", "id app_code page_name usable json_config"),
                    ("pbWebDyncCode", "id dync_ui_id name script"));
            if (command.Sql.Contains("=@key")) return [new() { ["pageId"] = "p" }];
            if (command.Sql.Contains("[pbWebDyncCode]")) return [Hit("p", "script", "return true")];
            throw new SqlMcpException(Core.SqlErrorCatalog.ClassifySqlError(number), "private", sqlErrorNumber: number);
        });
        Assert.True(result.Incomplete);
        Assert.Equal("script", Assert.Single(Assert.Single(result.Pages).Evidence).Column);
        var failed = result.Coverage.Single(c => c.Source.EndsWith("/pbWebDyncUI"));
        Assert.Equal("unavailable", failed.Status);
        Assert.DoesNotContain("private", string.Join(" ", failed.Issues));
        Assert.Contains(number.ToString(CultureInfo.InvariantCulture), string.Join(" ", failed.Issues));
    }

    [Theory]
    [InlineData(ErrorCodes.SqlServerPermissionRequired, 229)]
    [InlineData(ErrorCodes.SqlServerPermissionRequired, 297)]
    [InlineData(ErrorCodes.SqlGuardRejected, 245)]
    [InlineData(ErrorCodes.SqlConnectionFailed, 468)]
    [InlineData(ErrorCodes.UnknownError, 12345)]
    public async Task SourceFailuresOutsideTheAllowListPropagate(string code, int number)
    {
        var error = new SqlMcpException(code, "stop", sqlErrorNumber: number);
        var thrown = await Assert.ThrowsAsync<SqlMcpException>(() =>
            Run(PageSelection.Resolve(["dyncui"], null, "Editor"), null, command =>
                command.Sql.Contains("sys.tables") ? Schema(("pbWebDyncUI", "id page_name")) : throw error));
        Assert.Same(error, thrown);
    }

    private static Task<LowCodeResult> Run(PageSelection selection, string? keyword,
        Func<LowCodeCommand, List<LowCodeRow>> read, int limit = 10, bool definitions = true, int maxRows = 500)
    {
        return new LowCodeAnalysis(new ExecutionLimits(new LimitOptions { MaxRows = maxRows }), definitions, (command, _) =>
        {
            ParseSql(command.Sql);
            return Task.FromResult(read(command));
        }).RunAsync(selection, keyword, limit, CancellationToken.None);
    }

    internal static void ParseSql(string sql)
    {
        new TSql160Parser(true).Parse(new StringReader(sql), out var errors);
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.Line}: {e.Message}")) + "\n" + sql);
    }

    private static List<LowCodeRow> Schema(params (string Table, string Columns)[] tables) =>
        tables.SelectMany(t => t.Columns.Split(' ').Select(c => new LowCodeRow
            { ["tableName"] = t.Table, ["columnName"] = c })).ToList();

    private static LowCodeRow Hit(string page, string column, string value) => new()
    {
        ["pageId"] = page, ["sourceColumn"] = column, ["snippet"] = value, ["snippetStart"] = "1",
        ["textUnits"] = value.Length.ToString(CultureInfo.InvariantCulture)
    };
}
