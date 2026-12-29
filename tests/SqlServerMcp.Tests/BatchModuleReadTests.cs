using System.Text.Json;
using SqlServerMcp.Features;
using SqlServerMcp.Features.Batch;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class BatchModuleReadTests
{
    private readonly MetadataBatchService _api = SqlServerRouterTests.Router().Lookup("dev", "Test").Metadata.Batch;
    private const string Op = "get_module_definition";
    private int _reads;

    private async Task<SqlMetadataService.ModuleDefinitionInfo> Load(string schema, string name, CancellationToken ct)
    {
        var read = Interlocked.Increment(ref _reads);
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        if (name == "Missing") throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Missing");
        return new(schema, name, "P", "SQL_STORED_PROCEDURE", default, default, true, false,
            $"CREATE PROC {schema}.{name} AS\nSELECT {read} AS Revision;\nSELECT 42 AS Answer;");
    }

    private async Task<JsonElement> Batch(params MetadataBatchRequest[] requests) =>
        JsonSerializer.SerializeToElement(await _api.BatchMetadataCoreAsync(requests, default, Load), JsonResponse.Options)
            .GetProperty("items");

    [Fact]
    public async Task QualifiedNamesShareOneInFlightReadButNotSelectionsOrLaterBatches()
    {
        var outline = new MetadataBatchRequest(Op, Name: "P", Outline: true);
        var items = await Batch(outline, new(Op, Name: "Test.dbo.P", StartLine: 2, EndLine: 2),
            new(Op, Schema: "dbo", Name: "P", Keyword: "Answer", ContextLines: 0));
        Assert.Equal(1, _reads);
        var first = items[0].GetProperty("result");
        Assert.True(first.TryGetProperty("outline", out _));
        Assert.Equal("SELECT 1 AS Revision;", items[1].GetProperty("result").GetProperty("definition").GetString());
        Assert.Equal("SELECT 42 AS Answer;", items[2].GetProperty("result").GetProperty("definition").GetString());
        var hash = first.GetProperty("definitionSha256").GetString();
        Assert.All(items.EnumerateArray(), item =>
            Assert.Equal(hash, item.GetProperty("result").GetProperty("definitionSha256").GetString()));
        var later = await Batch(outline);
        Assert.Equal(2, _reads);
        Assert.NotEqual(hash, later[0].GetProperty("result").GetProperty("definitionSha256").GetString());
    }

    [Fact]
    public async Task PreserveIdentifierCaseAndConfineFailuresToTheSameTarget()
    {
        var items = await Batch(new(Op, Name: "P"), new(Op, Name: "p"), new(Op, Name: "report.P"),
            new(Op, Name: "Report.P"), new(Op, Name: "Missing"), new(Op, Name: "dbo.Missing", Outline: true));
        Assert.Equal(5, _reads);
        Assert.Equal(new[] { true, true, true, true, false, false },
            items.EnumerateArray().Select(item => item.GetProperty("ok").GetBoolean()));
        await Batch(new MetadataBatchRequest(Op, Name: "Missing"));
        Assert.Equal(6, _reads);
    }

    [Fact]
    public async Task InvalidLateSelectionOrCancelledBatchNeverReads()
    {
        var first = new MetadataBatchRequest(Op, Name: "P");
        await Assert.ThrowsAsync<SqlMcpException>(() => Batch(first, first with { Outline = true, Keyword = "x" }));
        await Assert.ThrowsAsync<SqlMcpException>(() => Batch(first, first with { Name = "History.dbo.P" }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _api.BatchMetadataCoreAsync([first, first], new CancellationToken(true), Load));
        Assert.Equal(0, _reads);
    }

    [Fact]
    public async Task LowCodePermissionFailureRejectsTheWholeBatchBeforeModuleReads()
    {
        var denied = await Assert.ThrowsAsync<SqlMcpException>(() => Batch(new(Op, Name: "P"),
            new("verify_config_patch_file", FilePath: Path.Combine(Path.GetTempPath(), "unused.sql"))));
        Assert.Equal(ErrorCodes.SqlGuardRejected, denied.ErrorCode);
        Assert.Contains("requests[1]", denied.Message);
        Assert.Equal(0, _reads);
    }

    [Fact]
    public async Task ExecutionUsesThePreflightedRequestsAndPreservesOperationSpelling()
    {
        const string alias = " Get_Module_Definition ";
        MetadataBatchRequest[] input = [new(Op, Name: "P"), new(alias, Name: "[Test].[dbo].[P]", Outline: true)];
        var result = await _api.BatchMetadataCoreAsync(input, default, (schema, name, ct) =>
        {
            // A callback changing the caller's array must not replace an already authorized item.
            input[1] = new(Op, Name: "Different");
            return Load(schema, name, ct);
        });
        var items = JsonSerializer.SerializeToElement(result, JsonResponse.Options).GetProperty("items");
        Assert.Equal(1, _reads);
        Assert.Equal(alias, items[1].GetProperty("operation").GetString());
        Assert.True(items[1].GetProperty("result").TryGetProperty("outline", out _));
    }
}
