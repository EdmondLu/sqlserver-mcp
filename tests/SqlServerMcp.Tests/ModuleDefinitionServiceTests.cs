using System.Text.Json;
using SqlServerMcp.Core;
using SqlServerMcp.Features;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class ModuleDefinitionServiceTests
{
    private const string Script = "CREATE PROC dbo.P AS\r\nCREATE TABLE #t(id int);\r\nSELECT 1;\r\nSELECT 2;\r\n";

    private sealed class Reader : IModuleReader
    {
        internal int Reads { get; private set; }

        public Task<SqlMetadataService.ModuleDefinitionInfo> ReadModuleAsync(
            string schema, string name, CancellationToken cancellationToken)
        {
            Assert.Equal(("dbo", "P"), (schema, name));
            Reads++;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new SqlMetadataService.ModuleDefinitionInfo(
                schema, name, "procedure", "SQL_STORED_PROCEDURE", default, default, true, false, Script));
        }
    }

    [Theory]
    [InlineData(true, "x", null, null)]
    [InlineData(true, null, 1, null)]
    [InlineData(false, null, 0, null)]
    [InlineData(false, null, null, 0)]
    public async Task RejectsInvalidSelectionsBeforeReading(bool outline, string? keyword, int? start, int? occurrence)
    {
        var reader = new Reader();
        var service = new ModuleDefinitionService(reader, 1, (_, _) => Assert.Fail());
        var error = await Assert.ThrowsAsync<SqlMcpException>(() => service.GetModuleDefinitionAsync(
            "dbo", "P", keyword, null, start, null, null, null, null, null, occurrence, true, false, default, outline));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
        Assert.Equal(0, reader.Reads);
    }

    [Fact]
    public async Task TempAnalysisIgnoresEveryDefinitionOptionAndReadsOnce()
    {
        var reader = new Reader();
        var service = new ModuleDefinitionService(reader, 1, (_, _) => Assert.Fail());
        var result = await service.GetModuleDefinitionAsync("dbo", "P", "", ["x"], 0, -1, 0, 1, 1, 1, 0,
            false, true, default, outline: true, analyzeTempTables: true);
        var json = JsonSerializer.SerializeToElement(result, JsonResponse.Options);
        Assert.Equal(1, reader.Reads);
        Assert.Equal(4, json.GetProperty("lineCount").GetInt32());
        Assert.Equal(1, json.GetProperty("tempTableCount").GetInt32());
        Assert.Single(json.GetProperty("tempTables").EnumerateArray());
        Assert.False(json.TryGetProperty("selection", out _));
    }

    [Theory]
    [InlineData(false, null, null, "full")]
    [InlineData(false, null, 2, "line_range")]
    [InlineData(false, "SELECT", null, "keyword")]
    [InlineData(true, null, null, "outline")]
    public async Task BudgetsExactlyTheReturnedProjection(bool outline, string? keyword, int? start, string mode)
    {
        var reader = new Reader();
        var checks = new List<(object Value, string? Hint)>();
        var service = new ModuleDefinitionService(reader, 1, (value, hint) => checks.Add((value, hint)));
        var result = await service.GetModuleDefinitionAsync("dbo", "P", keyword, null, start, null, 0, 0, 0, 1,
            keyword is null ? null : 2, true, true, default, outline);
        Assert.Equal(1, reader.Reads);
        var check = Assert.Single(checks);
        Assert.Same(result, check.Value);
        Assert.Contains(outline ? "smaller section" : "keyword/keywords", check.Hint);
        var json = JsonSerializer.SerializeToElement(result, JsonResponse.Options);
        var selection = json.GetProperty("selection");
        Assert.Equal(mode, selection.GetProperty(outline ? "mode" : "reason").GetString());
        if (outline)
        {
            Assert.Equal(JsonValueKind.Null, json.GetProperty("definition").ValueKind);
            Assert.Single(json.GetProperty("outline").GetProperty("tempTables").EnumerateArray());
            return;
        }
        var info = json.GetProperty("resultInfo");
        if (mode == "full")
        {
            Assert.Equal(JsonValueKind.Null, info.GetProperty("limit").ValueKind);
            Assert.Equal(4, info.GetProperty("returned").GetInt32());
        }
        else
        {
            Assert.Equal(1, info.GetProperty("limit").GetInt32());
            Assert.Equal(mode == "keyword" ? "4: SELECT 2;" : "2: CREATE TABLE #t(id int);",
                json.GetProperty("definition").GetString());
            Assert.Equal(mode == "line_range", info.GetProperty("truncated").GetBoolean());
        }
    }

    [Fact]
    public async Task PropagatesCancellationAndBudgetFailureWithoutRetry()
    {
        var reader = new Reader();
        var failure = new SqlMcpException(ErrorCodes.ResultTooLarge, "budget");
        var service = new ModuleDefinitionService(reader, 1, (_, _) => throw failure);
        Task<object> Read(CancellationToken token) => service.GetModuleDefinitionAsync(
            "dbo", "P", null, null, null, null, null, null, null, null, null, true, false, token);
        var token = new CancellationToken(true);
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(token));
        Assert.Equal(token, cancelled.CancellationToken);
        Assert.Same(failure, await Assert.ThrowsAsync<SqlMcpException>(() => Read(default)));
        Assert.Equal(2, reader.Reads);
    }
}
