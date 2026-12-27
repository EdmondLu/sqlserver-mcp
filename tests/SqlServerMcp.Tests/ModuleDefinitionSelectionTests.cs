using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class ModuleDefinitionSelectionTests
{
    [Theory]
    [InlineData(20, false)]
    [InlineData(21, true)]
    public void KeywordLimitCountsOnlyDistinctNonblankTerms(int count, bool truncated)
    {
        var terms = Enumerable.Range(1, count).Select(i => $"item{i:D2}").ToArray();
        var slice = SqlMetadataService.BuildModuleDefinitionSlice(
            "item01\nITEM20\nitem21", " item01 ", [" ", "ITEM01", .. terms.Skip(1)],
            null, null, 0, null, null, null, null, true, 500);

        Assert.Equal(terms[..20], slice.Keywords);
        Assert.Equal([1, 2], slice.MatchedLines);
        Assert.Equal(truncated, slice.KeywordsTruncated);
        Assert.False(slice.MatchesTruncated);
        Assert.Equal(truncated, slice.Truncated);
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(101, true)]
    public void DefaultMatchLimitCountsLinesBeforeContextExpansion(int count, bool truncated)
    {
        var definition = string.Join('\n', Enumerable.Repeat("hit hit", count));
        var slice = SqlMetadataService.BuildModuleDefinitionSlice(definition, "hit", null, null, 0, 500);

        Assert.Equal(100, slice.MaxMatches);
        Assert.Equal(count, slice.TotalMatchingLines);
        Assert.Equal(100, slice.SelectedLineCount);
        Assert.Equal(truncated, slice.MatchesTruncated);
        Assert.Equal(truncated, slice.Truncated);
    }

    [Fact]
    public void EffectiveLimitsAreReportedEvenWhenContextIncludesAnotherHit()
    {
        var slice = SqlMetadataService.BuildModuleDefinitionSlice(
            "hit\nhit\nother\nhit", "hit", null, null, null, 99, -1, 1, 0, null, true, 500);

        Assert.Equal(50, slice.ContextLines);
        Assert.Equal(0, slice.BeforeLines);
        Assert.Equal(1, slice.AfterLines);
        Assert.Equal(1, slice.MaxMatches);
        Assert.Equal(3, slice.TotalMatchingLines);
        Assert.Equal([1, 2], slice.MatchedLines);
        Assert.True(slice.MatchesTruncated);
        Assert.True(slice.Truncated);
    }

    [Theory]
    [InlineData(2, "hit B")]
    [InlineData(3, "")]
    public void OccurrenceSelectsFromAllHitsWithoutMatchLimitTruncation(int occurrence, string expected)
    {
        var slice = SqlMetadataService.BuildModuleDefinitionSlice(
            "hit A\nhit B", "hit", null, null, null, 0, null, null, 1, occurrence, true, 500);

        Assert.Equal(expected, slice.Definition);
        Assert.Equal(2, slice.TotalMatchingLines);
        Assert.Null(slice.MaxMatches);
        Assert.False(slice.MatchesTruncated);
        Assert.False(slice.Truncated);
    }

    [Fact]
    public void OccurrenceStillReportsLineBudgetTruncation()
    {
        var slice = SqlMetadataService.BuildModuleDefinitionSlice(
            "hit A\nhit B\ncontext", "hit", null, null, null, 0, 0, 1, 1, 2, true, 1);

        Assert.Equal([2], slice.MatchedLines);
        Assert.False(slice.MatchesTruncated);
        Assert.True(slice.Truncated);
    }

    [Fact]
    public void LineRangeMarksHitsWithoutApplyingKeywordMatchLimit()
    {
        var slice = SqlMetadataService.BuildModuleDefinitionSlice(
            "hit A\nhit B\nhit C", "hit", null, 1, 2, 0, null, null, 1, null, true, 500);

        Assert.Equal([1, 2], slice.MatchedLines);
        Assert.Null(slice.TotalMatchingLines);
        Assert.Null(slice.MaxMatches);
        Assert.False(slice.MatchesTruncated);
        Assert.False(slice.Truncated);
    }
}
