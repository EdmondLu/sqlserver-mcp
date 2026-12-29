using System.Data;
using SqlServerMcp.Configuration;
using SqlServerMcp.Extensions.LowCode;
using SqlServerMcp.Features.LowCode;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Tests;

public sealed class LowCodeConfigSearchTests
{
    [Fact]
    public void CatalogKeepsIndependentProfileAndPatchTargets()
    {
        Assert.Empty(LowCodeCatalog.Build([]).Targets);
        var dep = LowCodeCatalog.Build(["dep"]).Targets;
        var dyn = LowCodeCatalog.Build(["dyncui"]).Targets;
        Assert.All(dep, target => Assert.Equal("dep", target.Profile));
        Assert.All(dyn, target => Assert.Equal("dyncui", target.Profile));
        var both = LowCodeCatalog.Build(["dep", "dep", "dyncui"]).Targets;
        Assert.Equal(dep.Length + dyn.Length, both.Length);
        Assert.Equal(both.Length, both.Select(t => (t.Schema, t.Table, t.TextColumn)).Distinct().Count());
        Assert.Contains(dep, t => t.Table == "pb_web_query_item" && t.TextColumn == "count_sql_script");
        Assert.Contains(dep, t => t.Table == "pb_web_form" && t.TextColumn == "after_send_to_audit_sql");
        Assert.Contains(dep, t => t.Table == "pbBillType" && t.TextColumn == "sAuditFinishEvent");
        Assert.Contains(dyn, t => t.Table == "pbWebDyncUISql" && t.TextColumn == "sql_text");
        Assert.Contains(dyn, t => t.Table == "pbWebDyncCode" && t.TextColumn == "script");
        Assert.Equal(2, dyn.Count(t => t.TextColumn == "json_config"));
        var labels = (IList<string>)both[0].LabelColumns;
        Assert.Throws<NotSupportedException>(() => labels[0] = "changed");
        Assert.DoesNotContain("changed", dep[0].LabelColumns);
        Assert.DoesNotContain("changed", LowCodeCatalog.Build(["dep"]).Targets[0].LabelColumns);
    }

    [Fact]
    public async Task UnavailableColumnsAreReportedWithoutUnverifiedReadsOrMutation()
    {
        var optional = new TextSearchTargetOptions
        {
            Profile = "dep", Table = "Form", TextColumn = "script", NameColumn = "title", KeyColumn = "id",
            UpdatedAtColumn = "changedAt", LabelColumns = ["area", "caption"], ContentKindColumn = "kind"
        };
        TextSearchTargetOptions[] targets =
        [
            optional,
            new() { Profile = "dep", Table = "Form", TextColumn = "unknown" },
            new() { Profile = "dep", Table = "Absent", TextColumn = "script" },
            new() { Profile = "dyncui", Table = "Chart", TextColumn = "json" }
        ];
        var lookup = new Dictionary<string, HashSet<string>>
        {
            ["dbo.Form"] = ["script", "id", "area"],
            ["dbo.Chart"] = ["json"]
        };
        var result = await LowCodeService.CollectConfigPageAsync(targets, lookup, 0, 5, (target, _) =>
        {
            if (target.Table == "Chart")
                return Task.FromResult<List<object>>(["b"]);
            Assert.Equal("script", target.TextColumn);
            Assert.Equal("Form", target.Table);
            Assert.Null(target.NameColumn);
            Assert.Null(target.UpdatedAtColumn);
            Assert.Null(target.ContentKindColumn);
            Assert.Equal<string>(["area"], target.LabelColumns);
            Assert.Equal("id", target.KeyColumn);
            var query = LowCodeService.ConfigMatchQuery(target, ["find"], 8, null, false, 240, 1000);
            Assert.DoesNotContain("[title]", query.Sql);
            Assert.DoesNotContain("[changedAt]", query.Sql);
            LowCodeAnalysisTests.ParseSql(query.Sql);
            return Task.FromResult<List<object>>(["a"]);
        });
        Assert.Equal(["a", "b"], result.Items);
        Assert.Equal(["partial", "missing_text_column", "missing_table_or_not_visible", "searched"],
            result.Coverage.Select(c => c.Status));
        Assert.Equal(2, result.Searched.Length);
        Assert.Equal("title", optional.NameColumn);
        Assert.Equal<string>(["area", "caption"], optional.LabelColumns);
        Assert.False(result.HasMore);
    }

    [Fact]
    public async Task ProfilesInterleaveWithoutGapsAcrossOffsetsChangedPageSizesAndExhaustedSources()
    {
        TextSearchTargetOptions[] sources =
        [
            new() { Profile = "dep", Table = "Form", TextColumn = "script" },
            new() { Profile = "dep", Table = "Field", TextColumn = "script" },
            new() { Profile = "dyncui", Table = "Chart", TextColumn = "script" }
        ];
        var lookup = sources.ToDictionary(t => "dbo." + t.Table, _ => new HashSet<string> { "script" });
        string[] expected = ["f1","c1","f2","c2","f3","f4","a1","a2"];
        var all = new List<object>();
        foreach (var limit in new[] { 1, 3, 2, 2 })
        {
            var page = await LowCodeService.CollectConfigPageAsync(sources, lookup, all.Count, limit, Read);
            Assert.Equal(limit, page.Items.Length);
            Assert.Equal(limit, page.Coverage.Sum(c => c.Returned));
            if (all.Count == 0)
            {
                Assert.Equal("not_searched", page.Coverage[1].Status);
                Assert.Equal("limit_reached", page.Coverage[2].Status);
                Assert.Equal(0, page.Coverage[2].Returned);
                Assert.Equal(2, page.Searched.Length);
            }
            all.AddRange(page.Items);
            Assert.Equal(all.Count != expected.Length, page.HasMore);
        }
        Assert.Equal(expected, all.Cast<string>());

        static Task<List<object>> Read(TextSearchTargetOptions target, int take)
        {
            object[] rows = target.Table switch
            {
                "Chart" => ["c1", "c2"],
                "Field" => ["a1", "a2"],
                _ => ["f1", "f2", "f3", "f4"]
            };
            return Task.FromResult(rows.Take(take).ToList());
        }
    }

    [Fact]
    public async Task SchemaDriftDoesNotDiscardAnotherProfileAndCancellationIsNotSwallowed()
    {
        TextSearchTargetOptions[] targets =
        [
            new() { Profile = "dep", Table = "A", TextColumn = "script" },
            new() { Profile = "dyncui", Table = "B", TextColumn = "script" }
        ];
        var lookup = targets.ToDictionary(t => "dbo." + t.Table, _ => new HashSet<string> { "script" });
        var page = await LowCodeService.CollectConfigPageAsync(targets, lookup, 0, 1,
            (t, _) => t.Table == "A" ? throw new SqlMcpException(ErrorCodes.SqlInvalidColumn, "gone", sqlErrorNumber: 207)
                : Task.FromResult<List<object>>(["ok"]));
        Assert.Equal("ok", Assert.Single(page.Items));
        Assert.Equal("schema_changed", page.Coverage[0].Status);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LowCodeService.CollectConfigPageAsync(targets, lookup, 0, 1, (_, _) => throw new OperationCanceledException()));
    }

    [Fact]
    public void ConfigQueryUsesServerPositionsOnFullValuesForAllProfilesAndNeverInterpolatesSearchTerms()
    {
        const string term = "needle%'[_]";
        foreach (var target in LowCodeCatalog.Build(["dep", "dyncui"]).Targets)
        {
            var query = LowCodeService.ConfigMatchQuery(target, [term, "next"], 10, "usable", true, 240, 200);
            Assert.DoesNotContain(term, query.Sql);
            Assert.Contains(query.Parameters, p => p.SqlDbType == SqlDbType.NVarChar && term.Equals(p.Value));
            Assert.Contains("CHARINDEX(n.needle,c.body)", query.Sql);
            Assert.Contains("match_start=h.pos", query.Sql);
            Assert.Contains("SUBSTRING(h.body", query.Sql);
            Assert.Contains("CONVERT(nvarchar(max),src.[" + target.TextColumn + "])", query.Sql);
            Assert.Equal(target.TextColumn, query.Columns[0].Column);
            LowCodeAnalysisTests.ParseSql(query.Sql);
        }
    }

    [Fact]
    public void AllAdapterQueriesAreParameterizedAndParseWithoutLiveSqlServer()
    {
        const string key = "sample'[]%_";
        var types = Frameworks.Enabled(["dep", "dyncui"]);
        var tables = new Dictionary<string, HashSet<string>>();
        foreach (var type in types)
        {
            tables[type.Table] = [.. type.Selectors, .. type.Labels, "id", "bill_type_no"];
            foreach (var source in type.Sources)
            {
                if (!tables.TryGetValue(source.Table, out var columns))
                    tables[source.Table] = columns = [];
                columns.UnionWith([.. source.Columns, .. source.Labels, source.Key, "source_type", "source_id",
                    "form_id", "query_id", "query_item_id", "dync_ui_id"]);
            }
        }
        var layout = new Layout(tables);
        foreach (var type in types)
        foreach (var source in type.Sources)
        foreach (var inspect in new[] { true, false })
        {
            var missing = new List<string>();
            var query = LowCodeSql.Evidence(type, source, layout, missing, inspect ? key : null,
                inspect ? null : key, [new Via("dbo", "ViewName", "dbo.Sample")], 6, 100, out var path);
            Assert.NotNull(query);
            Assert.NotNull(path);
            Assert.Empty(missing);
            Assert.DoesNotContain(key, query.Sql);
            Assert.Contains(query.Parameters, parameter => key.Equals(parameter.Value));
            Assert.DoesNotContain("ViewName", query.Sql);
            LowCodeAnalysisTests.ParseSql(query.Sql);
        }
    }
}
