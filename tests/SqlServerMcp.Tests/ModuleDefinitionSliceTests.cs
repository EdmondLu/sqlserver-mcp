using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class ModuleDefinitionSliceTests
{
    [Fact]
    public void Outline_LineNumbersCanBeUsedDirectlyForSlicesAfterLexicalErrors()
    {
        const string definition = "CREATE PROC dbo.Sample AS\r\n-- 1. Header\r\nSELECT 'unterminated\r\n-- 二、处理\r\n";
        var summary = SqlMetadataService.BuildModuleOutline(
            new("dbo", "Sample", "procedure", "SQL_STORED_PROCEDURE", default, default, true, false, definition));
        using var json = System.Text.Json.JsonDocument.Parse(JsonResponse.Success(summary));
        var comments = json.RootElement.GetProperty("outline").GetProperty("sectionComments");
        var line = comments[1].GetProperty("line").GetInt32();
        var slice = SqlMetadataService.BuildModuleDefinitionSlice(definition, null, line, line, null, 500);
        Assert.Equal(4, line);
        Assert.Equal("-- 二、处理", slice.Definition);
        Assert.Equal(slice.TotalLines, json.RootElement.GetProperty("lineCount").GetInt32());
    }

    [Fact]
    public void BuildModuleDefinitionSlice_ReturnsKeywordContextWithoutLineArrayWhenFlagIsFalse()
    {
        const string definition = """
                                  CREATE PROC dbo.Sample
                                  AS
                                  BEGIN
                                      SELECT Id
                                      FROM dbo.Customer
                                      WHERE Name = @name
                                  END
                                  """;

        var slice = SqlMetadataService.BuildModuleDefinitionSlice(
            definition,
            "Customer",
            null,
            null,
            1,
            500);

        Assert.True(slice.IsPartial);
        Assert.Equal("keyword", slice.Reason);
        Assert.Equal([5], slice.MatchedLines);
        Assert.Equal(4, slice.StartLine);
        Assert.Equal(6, slice.EndLine);
        Assert.Contains("FROM dbo.Customer", slice.Definition);
        Assert.DoesNotContain("5: ", slice.Definition);
        var segment = Assert.Single(slice.Slices);
        Assert.Equal(4, segment.StartLine);
        Assert.Equal(6, segment.EndLine);
        Assert.Equal(3, segment.LineCount);
    }

    [Fact]
    public void BuildModuleDefinitionSlice_ReturnsCompactNumberedTextWhenIncludeLineNumbersIsTrue()
    {
        const string definition = "CREATE PROC dbo.Sample\nAS\nBEGIN\n    SELECT Id\n    FROM dbo.Customer\nEND";

        var fullNumbered = SqlMetadataService.BuildModuleDefinitionSlice(
            definition,
            null,
            null,
            null,
            null,
            500,
            includeLineNumbers: true);

        Assert.False(fullNumbered.IsPartial);
        Assert.Empty(fullNumbered.Slices);
        Assert.Contains("1: CREATE PROC dbo.Sample", fullNumbered.Definition);
        Assert.Contains("5:     FROM dbo.Customer", fullNumbered.Definition);

        var partialNumbered = SqlMetadataService.BuildModuleDefinitionSlice(
            definition,
            "Customer",
            null,
            null,
            0,
            500,
            includeLineNumbers: true);

        Assert.True(partialNumbered.IsPartial);
        Assert.Equal("5:     FROM dbo.Customer", partialNumbered.Definition);
        var seg = Assert.Single(partialNumbered.Slices);
        Assert.Equal(5, seg.StartLine);
        Assert.Equal(5, seg.EndLine);
        Assert.Equal(1, seg.LineCount);
    }

    [Fact]
    public void BuildModuleDefinitionSlice_ReturnsLineRange()
    {
        const string definition = "line 1\nline 2\nline 3\nline 4";

        var slice = SqlMetadataService.BuildModuleDefinitionSlice(
            definition,
            null,
            2,
            3,
            null,
            500);

        Assert.Equal("line 2" + Environment.NewLine + "line 3", slice.Definition);
        Assert.Equal(2, slice.StartLine);
        Assert.Equal(3, slice.EndLine);
        Assert.True(slice.IsPartial);
    }

    [Fact]
    public void BuildModuleDefinitionSlice_DoesNotTruncateFullDefinition()
    {
        var definition = string.Join('\n', Enumerable.Range(1, 10).Select(line => $"line {line}"));

        var slice = SqlMetadataService.BuildModuleDefinitionSlice(
            definition,
            null,
            null,
            null,
            null,
            3);

        Assert.False(slice.IsPartial);
        Assert.False(slice.Truncated);
        Assert.Empty(slice.Slices);
        Assert.Equal(10, slice.SelectedLineCount);
        Assert.Contains("line 10", slice.Definition);
    }

    [Fact]
    public void BuildModuleDefinitionSlice_RejectsInvalidLineRange()
    {
        var ex = Assert.Throws<SqlMcpException>(() => SqlMetadataService.BuildModuleDefinitionSlice(
            "line 1\nline 2",
            null,
            3,
            null,
            null,
            500));

        Assert.Equal(ErrorCodes.ConfigInvalid, ex.ErrorCode);
    }

    [Fact]
    public void BuildModuleDefinitionSlice_SupportsMultipleKeywordsAndOccurrence()
    {
        const string definition = """
                                  line 1
                                  UPDATE A SET value=1
                                  line 3
                                  INSERT INTO B(id) SELECT 1
                                  line 5
                                  UPDATE A SET value=2
                                  """;

        var slice = SqlMetadataService.BuildModuleDefinitionSlice(
            definition,
            null,
            ["UPDATE A", "INSERT INTO"],
            null,
            null,
            0,
            0,
            0,
            10,
            2,
            true,
            500);

        Assert.Equal("keywords", slice.Reason);
        Assert.Equal([4], slice.MatchedLines);
        Assert.Equal("INSERT INTO B(id) SELECT 1", slice.Definition);
    }

    [Fact]
    public void BuildModuleDefinitionSlice_PreservesDiscontinuousSliceBoundariesWithRangeMetadataOnly()
    {
        var definition = string.Join('\n', Enumerable.Range(1, 12).Select(line => $"line {line}"));

        var slice = SqlMetadataService.BuildModuleDefinitionSlice(
            definition,
            null,
            ["line 2", "line 10"],
            null,
            null,
            0,
            0,
            0,
            10,
            null,
            true,
            500);

        Assert.Equal(2, slice.Slices.Length);
        Assert.Collection(
            slice.Slices,
            first =>
            {
                Assert.Equal(2, first.StartLine);
                Assert.Equal(2, first.EndLine);
                Assert.Equal(1, first.LineCount);
            },
            second =>
            {
                Assert.Equal(10, second.StartLine);
                Assert.Equal(10, second.EndLine);
                Assert.Equal(1, second.LineCount);
            });
        Assert.Contains("-- ... omitted lines 3-9 ...", slice.Definition);
        Assert.Contains("line 2", slice.Definition);
        Assert.Contains("line 10", slice.Definition);
    }

    [Fact]
    public void EnsureQueryResultBudget_AppliesMaxResultMbToLargeModulePayloads()
    {
        var options = new SqlServerMcpOptions
        {
            Server = "localhost",
            Database = "SampleDb",
            CredentialTarget = "fake",
            Limits = new LimitOptions { MaxResultMb = 1 }
        };
        var factory = new SqlConnectionFactory(options, new StubCredentialReader());
        var service = new SqlMetadataService(options, factory,
            new ReadonlySqlGuard(options), ToolResponse.GetSuccessPayloadLengthBytes);

        var largePayload = new { definition = new string('A', 1_100_000) };
        var ex = Assert.Throws<SqlMcpException>(() => service.EnsureQueryResultBudget(
            largePayload,
            "Use keyword/keywords or startLine/endLine to slice large module definitions within maxResultMb."));

        Assert.Equal(ErrorCodes.ResultTooLarge, ex.ErrorCode);
        Assert.Contains("keyword/keywords", ex.Hint);
    }

    private sealed class StubCredentialReader : IWindowsCredentialReader
    {
        public WindowsCredential ReadGenericCredential(string target) => new("user", "pass");
    }
}
