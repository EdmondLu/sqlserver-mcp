using System.Text.Json;
using SqlServerMcp.Core;
using SqlServerMcp.Features;
using SqlServerMcp.Features.Catalog;
using SqlServerMcp.Infrastructure;
using static SqlServerMcp.Sql.SqlMetadataService;

namespace SqlServerMcp.Tests;

public sealed class DependencyServiceTests
{
    private static readonly DbObjectInfo Root = new(1, "dbo", "P1", "P", "SQL_STORED_PROCEDURE", default, default, null);

    private static DependencyEdge Edge(int from, int to) =>
        new(from, "dbo", $"P{from}", "P", to, "dbo", $"P{to}", "P");

    private static JsonElement Graph(string direction, int depth, int limit, params DependencyEdge[] edges) =>
        JsonSerializer.SerializeToElement(DependencyGraph.Build(Root, edges, direction, depth, limit), JsonResponse.Options);

    [Theory]
    [InlineData("callers", "P1,P3,P4")]
    [InlineData("callees", "P1,P2")]
    [InlineData("both", "P1,P2,P3,P4")]
    public void SingleHopRespectsDirectionAndDeduplicatesEdges(string direction, string expected)
    {
        var graph = Graph(direction, 1, 20, Edge(1, 2), Edge(1, 2), Edge(4, 1), Edge(3, 1), Edge(2, 5));
        var nodes = graph.GetProperty("nodes").EnumerateArray().ToArray();
        Assert.Equal(expected.Split(','), nodes.Select(node => node.GetProperty("name").GetString()));
        Assert.Equal(nodes.Length - 1, graph.GetProperty("edgeCount").GetInt32());
        Assert.Equal(0, nodes[0].GetProperty("depth").GetInt32());
        Assert.All(nodes.Skip(1), node => Assert.Equal(1, node.GetProperty("depth").GetInt32()));
        Assert.False(graph.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void CyclesRetainShortestDepthAndAnExtraDistinctEdgeTriggersTruncation()
    {
        DependencyEdge[] edges = [Edge(1, 2), Edge(2, 3), Edge(3, 1), Edge(3, 1)];
        var full = Graph("callees", 8, 3, edges);
        Assert.Equal(new[] { 0, 1, 2 }, full.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("depth").GetInt32()));
        Assert.Equal(3, full.GetProperty("edgeCount").GetInt32());
        Assert.False(full.GetProperty("truncated").GetBoolean());

        var limited = Graph("callees", 8, 2, edges);
        Assert.Equal(2, limited.GetProperty("edgeCount").GetInt32());
        Assert.True(limited.GetProperty("truncated").GetBoolean());
        Assert.Equal("P3", limited.GetProperty("edges")[1].GetProperty("to").GetProperty("name").GetString());
    }

    [Fact]
    public void UsagePagesRankDistinctSitesAndKeepTheCursorBoundToTheTarget()
    {
        var registry = SqlServerRouterTests.Router();
        var source = registry.Lookup("dev", "Test").Metadata;
        var other = registry.Lookup("mirror", "Test").Metadata;
        var module = new UsageMatch("module", "dbo", "P", "procedure", "SQL_STORED_PROCEDURE",
            "exact_identifier", "X", 1, 4, "SELECT X", 0.7, null);
        UsageMatch[] hits =
        [
            module,
            module with { Confidence = 0.9 },
            module with { LineNumber = 3 },
            new("column", "dbo", "T", "table", "USER_TABLE", "exact_column", "X", null, null, "col", 1, 2),
            new("dependency", "dbo", "V", "view", "VIEW", "sql_expression_dependency", "dbo.X",
                null, null, "dep", 1, null)
        ];
        JsonElement Page(int offset, string? cursor) => JsonSerializer.SerializeToElement(
            source.Dependencies.BuildUsagePage(hits, "X", "dbo", null, "ranked", 3, cursor, "query", offset),
            JsonResponse.Options);

        var page = Page(0, null);
        Assert.Equal(4, page.GetProperty("totalMatchCount").GetInt32());
        Assert.Equal(1, page.GetProperty("columnMatchCount").GetInt32());
        Assert.Equal(2, page.GetProperty("moduleMatchCount").GetInt32());
        Assert.Equal(3, page.GetProperty("sections").GetProperty("moduleMatches").GetProperty("total").GetInt32());
        Assert.Equal(0.9, page.GetProperty("matches")[2].GetProperty("confidence").GetDouble());
        var next = page.GetProperty("nextRequest");
        Assert.Equal("dev", next.GetProperty("connection").GetString());
        Assert.Equal("Test", next.GetProperty("database").GetString());
        Assert.Equal(JsonValueKind.Null, next.GetProperty("matchMode").ValueKind);
        var cursor = next.GetProperty("cursor").GetString();
        Assert.Equal(3, source.DecodeCursor(cursor, "query"));
        Assert.Throws<SqlMcpException>(() => other.DecodeCursor(cursor, "query"));

        var last = Page(3, cursor);
        Assert.False(last.GetProperty("hasMore").GetBoolean());
        Assert.Equal(3, Assert.Single(last.GetProperty("matches").EnumerateArray()).GetProperty("lineNumber").GetInt32());
        Assert.Equal(ErrorCodes.ConfigInvalid, Assert.Throws<SqlMcpException>(() => Page(5, cursor)).ErrorCode);
    }
}
