using System.Text.Json;
using SqlServerMcp.Features.Catalog;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using Xunit.Abstractions;

namespace SqlServerMcp.Tests;

public sealed class CalleeCallSiteTests(ITestOutputHelper output)
{
    private static DependencyService.CalleeCallSite[] ReadSites(string body, int limit = 50)
    {
        var sql = "CREATE PROCEDURE dbo.Sample AS\r\n" + body;
        var analysis = TsqlScriptAnalyzer.Analyze(sql);
        Assert.True(analysis.SyntaxValid);
        return DependencyService.BuildCalleeCallSites(sql, analysis.ObjectReferences, limit);
    }

    [Fact]
    public void ShortLinesAndSingleCallsKeepTrimmedContextAndOriginalFields()
    {
        const string shortLine = "  EXEC dbo.OneProc; EXEC dbo.TwoProc;  ";
        var longLine = $"  EXEC dbo.ThreeProc N'{new string('x', 800)}';  ";
        var sites = ReadSites(shortLine + "\r\n" + longLine);
        Assert.Equal([shortLine.Trim(), shortLine.Trim(), longLine.Trim()], sites.Select(s => s.Context));
        foreach (var site in sites)
        {
            var json = JsonSerializer.SerializeToElement(site, JsonResponse.Options);
            Assert.Equal(8, json.EnumerateObject().Count());
            Assert.Equal("procedure", json.GetProperty("type").GetString());
            Assert.Equal("module_static_call", json.GetProperty("source").GetString());
            Assert.Equal(0.90, json.GetProperty("confidence").GetDouble());
            Assert.False(json.TryGetProperty("contextTruncated", out _));
        }

        var limited = Assert.Single(ReadSites(longLine + "EXEC dbo.FourProc;", limit: 1));
        Assert.Equal((longLine + "EXEC dbo.FourProc;").Trim(), limited.Context);
    }

    [Theory]
    [InlineData(500, false)]
    [InlineData(501, true)]
    public void OnlyRepeatedLinesOverTheWindowSizeAreClipped(int length, bool clipped)
    {
        const string first = "EXEC dbo.FirstProc; ";
        const string last = "EXEC dbo.LastProc;";
        var line = first.PadRight(length - last.Length) + last;
        var sites = ReadSites(line);
        Assert.Equal(2, sites.Length);
        Assert.All(sites, site => Assert.Equal(clipped, site.ContextTruncated));
    }

    [Fact]
    public void RepeatedLongLinePreservesCallPositionsAndDoesNotSplitSurrogatePairs()
    {
        // Both tentative window boundaries for MiddleProc fall between surrogate pairs.
        const string before = "*/ EXEC ";
        const string after = "dbo.MiddleProc /*";
        var line = "   EXEC dbo.FirstProc; /*😀" + new string('a', 199 - before.Length) + before
            + after + new string('b', 299 - after.Length) + "😀*/; EXEC dbo.LastProc;  ";
        var sites = ReadSites(line);
        Assert.Equal(["FirstProc", "MiddleProc", "LastProc"], sites.Select(s => s.Name));
        Assert.Equal(1, sites[0].ContextStartColumn);
        Assert.Equal(line.Length, sites[^1].ContextEndColumn);
        Assert.Equal(498, sites[1].Context.Length);
        foreach (var site in sites)
        {
            Assert.Equal(2, site.LineNumber);
            Assert.Equal(line.IndexOf("dbo." + site.Name, StringComparison.Ordinal) + 1, site.ColumnNumber);
            Assert.True(site.ContextTruncated);
            Assert.InRange(site.Context.Length, 1, 500);
            Assert.InRange(site.ColumnNumber, site.ContextStartColumn, site.ContextEndColumn);
            Assert.Equal(line[(site.ContextStartColumn - 1)..site.ContextEndColumn], site.Context);
            Assert.False(char.IsLowSurrogate(site.Context[0]));
            Assert.False(char.IsHighSurrogate(site.Context[^1]));
            Assert.StartsWith("dbo." + site.Name, site.Context[(site.ColumnNumber - site.ContextStartColumn)..]);
        }
    }

    [Fact]
    public void FortyCallsOnOneLineKeepAllSitesWithLessThanOneFifthOfTheOriginalContextBytes()
    {
        var line = string.Join(" ", Enumerable.Range(1, 40)
            .Select(i => $"EXEC dbo.P{i:000} @x=N'{new string('A', 180)}';"));
        var sites = ReadSites(line);
        Assert.Equal(40, sites.Length);
        var original = sites.Select(s => s with { Context = line, ContextStartColumn = 0, ContextEndColumn = 0 });
        var options = new JsonSerializerOptions(JsonResponse.Options) { WriteIndented = false };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(sites, options);
        var originalSize = JsonSerializer.SerializeToUtf8Bytes(original, options).Length;
        output.WriteLine($"staticCallSites (UTF-8): {originalSize} -> {bytes.Length} bytes");
        Assert.True(bytes.Length * 5 < originalSize);
        using var json = JsonDocument.Parse(bytes);
        var first = json.RootElement[0];
        Assert.True(first.GetProperty("contextTruncated").GetBoolean());
        Assert.Equal(1, first.GetProperty("contextStartColumn").GetInt32());
        Assert.Equal(500, first.GetProperty("contextEndColumn").GetInt32());
    }
}
