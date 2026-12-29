using System.Data;
using System.Data.Common;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Extensions.LowCode;
using SqlServerMcp.Features.LowCode;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class LowCodeServiceTests
{
    private sealed class Reader(Func<string, IReadOnlyList<LowCodeParameter>, DataTable> read) : ILowCodeReader
    {
        public Task<List<T>> ReadAsync<T>(string sql, IReadOnlyList<LowCodeParameter> parameters,
            Func<DbDataReader, T> map, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var rows = read(sql, parameters);
            using var reader = rows.CreateDataReader();
            var result = new List<T>();
            while (reader.Read()) result.Add(map(reader));
            return Task.FromResult(result);
        }
    }

    internal static LowCodeService Service(Func<string, IReadOnlyList<LowCodeParameter>, DataTable> read,
        TextSearchTargetOptions[]? targets = null, Action<object, string?>? budget = null,
        string server = "a.invalid", bool viewDefinition = true)
    {
        var policy = new DatabasePolicy("fixture", new PermissionProfile
        {
            Permissions = viewDefinition ? ["SELECT", "VIEW DEFINITION"] : ["SELECT"]
        }, ["dyncui"]);
        var target = new LowCodeTarget("test", "Sample", new SearchPaging($"test\n{server}\nSample", JsonResponse.Options),
            new TextSearchOptions { Targets = [.. targets ?? []] },
            new ExecutionLimits(new LimitOptions { MaxRows = 3, LockTimeoutMs = 927 }), policy);
        return new LowCodeService(target, new Reader(read), budget ?? ((_, _) => { }));
    }

    internal static DataTable Rows(string[] columns, params object?[][] rows)
    {
        var data = new DataTable();
        foreach (var name in columns) data.Columns.Add(name, typeof(object));
        foreach (var row in rows) data.Rows.Add(row);
        return data;
    }

    [Fact]
    public async Task ConfigSearchBindsTheTargetAndServerOffsetsAcrossPageSizes()
    {
        TextSearchTargetOptions[] targets = [new()
        {
            Table = "Widget", TextColumn = "body", KeyColumn = "id", LabelColumns = ["title"]
        }];
        var searches = 0;
        DataTable Read(string sql, IReadOnlyList<LowCodeParameter> parameters)
        {
            if (sql.Contains("FROM sys.objects"))
            {
                Assert.Equal(["dbo", "Widget"], parameters.Select(p => (string)p.Value));
                Assert.All(parameters, p => Assert.Equal(128, p.Size));
                return Rows(["schema_name", "object_name", "column_name"],
                    ["dbo", "Widget", "body"], ["dbo", "Widget", "id"], ["dbo", "Widget", "title"], ["dbo", "Widget", "enabled"]);
            }

            searches++;
            Assert.Contains("SET LOCK_TIMEOUT 927;", sql);
            Assert.Contains("[enabled]", sql);
            Assert.DoesNotContain("needle_7", sql);
            Assert.Equal(["@limit", "@width", "@term0", "@term1"], parameters.Select(p => p.ParameterName));
            Assert.Equal("needle_7", parameters[3].Value);
            Assert.Equal(4000, parameters[3].Size);
            return Rows(["key_value", "name_value", "created_at_value", "updated_at_value", "created_by_value",
                    "updated_by_value", "content_kind_value", "usable_value", "usable_state", "label_0", "text_length",
                    "matched_snippet", "match_start", "term_index", "column_index", "text_preview"],
                ["7", null, null, null, null, null, null, "yes", 1, "A", 10L, "a\nneedle_7", 3L, 1, 0, "a\nneedle_7"],
                ["9", null, null, null, null, null, null, "yes", 1, "needle_7", 2L, "needle_7", 1L, 1, 1, "{}"]);
        }

        const string query = "one needle_7 NEEDLE_7";
        var service = Service(Read, targets);
        var page = Json(await service.SearchConfigTextAsync(query, null, 1, true, true, null, default));
        var next = page.GetProperty("nextRequest");
        Assert.Equal("test", next.GetProperty("connection").GetString());
        Assert.Equal("Sample", next.GetProperty("database").GetString());
        var first = page.GetProperty("items")[0];
        Assert.Equal("a needle_7", first.GetProperty("matchedSnippet").GetString());
        Assert.Equal(3, first.GetProperty("matchStart").GetInt32());
        Assert.True(first.GetProperty("usable").GetProperty("isUsable").GetBoolean());
        var cursor = next.GetProperty("cursor").GetString();
        Assert.NotNull(cursor);
        var second = Json(await service.SearchConfigTextAsync(query, null, 2, false, true, cursor, default));
        Assert.False(second.GetProperty("hasMore").GetBoolean());
        var last = Assert.Single(second.GetProperty("items").EnumerateArray());
        Assert.Equal("9", last.GetProperty("locator").GetProperty("keyValue").GetString());
        Assert.Equal("title", last.GetProperty("matchColumn").GetString());
        Assert.Equal("{}", last.GetProperty("textSnippet").GetString());
        Assert.Equal("json", last.GetProperty("contentKind").GetProperty("detected").GetString());
        await Assert.ThrowsAsync<SqlMcpException>(() => Service(Read, targets, server: "b.invalid")
            .SearchConfigTextAsync(query, null, 2, false, true, cursor, default));
        await Assert.ThrowsAsync<SqlMcpException>(() =>
            service.SearchConfigTextAsync(query, null, 2, false, false, cursor, default));
        Assert.Equal(2, searches);
    }

    [Fact]
    public async Task InvalidRequestsAndCancellationDoNotStartAnyRead()
    {
        var service = Service((_, _) => throw new InvalidOperationException("Unexpected database read."));
        await Assert.ThrowsAsync<SqlMcpException>(() =>
            service.SearchConfigTextAsync("missing", null, null, false, false, null, default));
        await Assert.ThrowsAsync<SqlMcpException>(() => service.VerifyConfigPatchFileAsync("relative.sql", null, true, default));
        await Assert.ThrowsAsync<SqlMcpException>(() => service.InspectLowcodePageAsync("abc", "dep", default));
        await Assert.ThrowsAsync<SqlMcpException>(() => service.InspectLowcodePageAsync("abc", null, default, [""]));
        await Assert.ThrowsAsync<SqlMcpException>(() => service.TraceLowcodeReferencesAsync(" ", null, 1, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.TraceLowcodeReferencesAsync("needle_7", "dyncui", 1, new CancellationToken(true)));
    }

    [Fact]
    public async Task InspectAndTraceUseIndependentAnalysesAndIncludeTheOriginalBudgetHints()
    {
        var hints = new List<string?>();
        var dependencies = 0;
        DataTable Read(string sql, IReadOnlyList<LowCodeParameter> parameters)
        {
            Assert.StartsWith("SET LOCK_TIMEOUT 927;\n", sql);
            if (sql.Contains("FROM sys.tables"))
                return Rows(["tableName", "columnName"], [DyncUiAdapter.Page, "id"], [DyncUiAdapter.Page, "page_name"]);
            if (sql.Contains("FROM sys.sql_expression_dependencies"))
            {
                dependencies++;
                Assert.Contains(parameters, p => p.ParameterName == "@key" && Equals(p.Value, "widget"));
                return Rows(["schemaName", "moduleName", "targetName"]);
            }
            Assert.Contains("FROM dbo.[pbWebDyncUI]", sql);
            Assert.Contains(parameters, p => p.ParameterName == "@key" && Equals(p.Value, "7") && p.Size == 512);
            return Rows(["pageId", "p_page_name", "p_usable"], [7, "example", null]);
        }

        var service = Service(Read, budget: (_, hint) => hints.Add(hint));
        var inspection = Assert.IsType<LowCodeResult>(
            await service.InspectLowcodePageAsync("dyncui:page:id:7", "dyncui", default));
        Assert.Equal("resolved", inspection.Status);
        Assert.Equal("dyncui:page:id:7", Assert.Single(inspection.Pages).PageRef);
        Assert.Contains("Use fields", Assert.Single(hints));
        var trace = Assert.IsType<LowCodeResult>(await service.TraceLowcodeReferencesAsync(" widget ", null, 999, default));
        Assert.Equal(3, trace.Limit);
        Assert.Empty(trace.Pages);
        Assert.Contains("Reduce limit", hints[1]);
        var restricted = Assert.IsType<LowCodeResult>(
            await Service(Read, viewDefinition: false).TraceLowcodeReferencesAsync("widget", null, 1, default));
        Assert.Contains(restricted.Coverage, source => source.Issues.Contains("VIEW DEFINITION not granted"));
        Assert.Equal(1, dependencies);
    }

    [Fact]
    public async Task PatchFileUsesOnlyAllowListedLocatorsAndSuppressesValuesByDefault()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sql");
        try
        {
            await File.WriteAllTextAsync(path, "UPDATE dbo.Widget SET body = N'expected' WHERE id = N'row-7';");
            var service = Service((sql, parameters) =>
            {
                Assert.Contains("SELECT TOP (2)", sql);
                Assert.DoesNotContain("row-7", sql);
                Assert.DoesNotContain("expected", sql);
                Assert.Equal(new LowCodeParameter("@locator0", SqlDbType.NVarChar, "row-7", 4000), Assert.Single(parameters));
                return Rows(["current_value"], ["expected"]);
            }, [new() { Table = "Widget", TextColumn = "body", KeyColumn = "id" }]);

            var result = Json(await service.VerifyConfigPatchFileAsync(path, null, false, default));
            Assert.False(result.GetProperty("executed").GetBoolean());
            Assert.False(result.GetProperty("databaseWritten").GetBoolean());
            Assert.Equal("deployed", result.GetProperty("deploymentState").GetString());
            var current = result.GetProperty("items")[0].GetProperty("current");
            Assert.Equal(JsonValueKind.Null, current.GetProperty("value").ValueKind);
            Assert.Equal(64, current.GetProperty("sha256").GetString()!.Length);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static JsonElement Json(object result) => JsonSerializer.SerializeToElement(result, JsonResponse.Options);
}
