using System.Text.Json;
using SqlServerMcp.Core;
using SqlServerMcp.Features.Catalog;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class ObjectOverviewPermissionTests
{
    private static SqlMcpException Denied(int number) =>
        new(Core.SqlErrorCatalog.ClassifySqlError(number), "driver-message", "driver-detail", sqlErrorNumber: number);

    private static Task<object[]> Rows(Exception? failure, string value) =>
        failure is null ? Task.FromResult<object[]>([value]) : Task.FromException<object[]>(failure);

    private static readonly SqlMetadataService.DbObjectInfo Procedure =
        new(1, "dbo", "Sample", "P", "SQL_STORED_PROCEDURE", default, default, null);

    [Fact]
    public async Task DirectOutgoingReturnsOnlyCatalogRowsWithoutReportingATextScan()
    {
        var reads = new DependencyService.DependencyReads(Rows(null, "target"), null, null);
        var result = JsonSerializer.SerializeToElement(await reads.CompleteAsync(Procedure), JsonResponse.Options);
        Assert.Equal("target", Assert.Single(result.GetProperty("outgoing").EnumerateArray()).GetString());
        Assert.False(result.GetProperty("textSearchIncluded").GetBoolean());
        Assert.False(result.TryGetProperty("incoming", out var incoming) && incoming.ValueKind != JsonValueKind.Null);
    }

    [Theory]
    [InlineData("P", true, true)]
    [InlineData("P", false, false)]
    [InlineData("U", true, false)]
    public async Task CatalogDenialKeepsFailureAndOnlySuggestsSourceForOutgoingModules(
        string type, bool outgoing, bool suggestSource)
    {
        var failure = Denied(229);
        var reads = new DependencyService.DependencyReads(
            outgoing ? Rows(failure, "") : null, outgoing ? null : Rows(failure, ""), null);
        var error = await Assert.ThrowsAsync<SqlMcpException>(() => reads.CompleteAsync(Procedure with { Type = type }));
        Assert.Equal(failure.ErrorCode, error.ErrorCode);
        Assert.Equal(229, error.SqlErrorNumber);
        Assert.Equal(failure.Detail, error.Detail);
        Assert.Contains("sys.sql_expression_dependencies", error.Hint);
        Assert.Equal(suggestSource, error.Hint!.Contains("outline=true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OtherCatalogErrorsKeepTheirOriginalDiagnostics()
    {
        var failure = new SqlMcpException(ErrorCodes.SqlTimeout, "timeout");
        var reads = new DependencyService.DependencyReads(Rows(failure, ""), null, null);
        Assert.Same(failure, await Assert.ThrowsAsync<SqlMcpException>(() => reads.CompleteAsync(Procedure)));
    }

    private static async Task<JsonElement> OverviewAsync(
        Exception? storage = null, Exception? outgoing = null, Exception? incoming = null,
        Exception? structure = null, bool includeDependencies = true, string type = "U",
        CancellationToken token = default)
    {
        var result = await CatalogService.BuildObjectOverviewAsync(
            new(1, "dbo", "Sample", type, ObjectTypeMapper.ToTypeDescription(type), default, default, "description"),
            null,
            () => storage is null ? Task.FromResult<object?>(new { rowCount = 42 }) : Task.FromException<object?>(storage),
            () => structure is null
                ? Task.FromResult(new CatalogService.OverviewStructure(
                    ["id"], ["ix"], new { checkDefinition = "id > 0" }, ["fk"], ["tr"]))
                : Task.FromException<CatalogService.OverviewStructure>(structure),
            includeDependencies ? () => new(
                Rows(outgoing, "target"), Rows(incoming, "caller"), Rows(null, "matched-snippet")) : null,
            token);
        return JsonSerializer.SerializeToElement(result, JsonResponse.Options);
    }

    [Theory]
    [InlineData(262, 229)]
    [InlineData(262, null)]
    [InlineData(null, 229)]
    [InlineData(null, null)]
    public async Task Table_PreservesAvailableSectionsAndReportsOnlyDeniedReads(int? storage, int? dependencies)
    {
        var denial = dependencies is int d ? Denied(d) : null;
        var card = await OverviewAsync(storage is int s ? Denied(s) : null, denial, denial);
        Assert.Equal("Sample", card.GetProperty("name").GetString());
        Assert.Equal("description", card.GetProperty("description").GetString());
        Assert.Equal("id", card.GetProperty("columns")[0].GetString());
        Assert.Equal("ix", card.GetProperty("indexes")[0].GetString());
        Assert.Equal("id > 0", card.GetProperty("constraints").GetProperty("checkDefinition").GetString());
        Assert.Equal("fk", card.GetProperty("foreignKeys")[0].GetString());
        Assert.Equal("tr", card.GetProperty("triggers")[0].GetString());

        Assert.Equal(storage.HasValue || dependencies.HasValue, card.GetProperty("incomplete").GetBoolean());
        var errors = card.GetProperty("unavailableSections").EnumerateArray().ToArray();
        Assert.Equal((storage.HasValue ? 1 : 0) + (dependencies.HasValue ? 1 : 0), errors.Length);
        Assert.DoesNotContain("driver-", card.GetRawText());
        if (storage.HasValue)
            AssertDenied("storage", storage.Value);
        else
            Assert.Equal(42, card.GetProperty("storage").GetProperty("rowCount").GetInt32());

        if (dependencies.HasValue)
        {
            AssertDenied("dependencies", dependencies.Value);
            Assert.DoesNotContain("matched-snippet", card.GetRawText());
        }
        else
        {
            var section = card.GetProperty("dependencies");
            Assert.Equal("target", section.GetProperty("outgoing")[0].GetString());
            Assert.Equal("caller", section.GetProperty("incoming")[0].GetString());
            Assert.Equal("matched-snippet", section.GetProperty("textMatches")[0].GetString());
            Assert.True(section.GetProperty("textSearchIncluded").GetBoolean());
        }

        void AssertDenied(string section, int number)
        {
            Assert.Equal(JsonValueKind.Null, card.GetProperty(section).ValueKind);
            var error = Assert.Single(errors, e => e.GetProperty("section").GetString() == section);
            Assert.Equal(ErrorCodes.SqlServerPermissionRequired, error.GetProperty("errorCode").GetString());
            Assert.Equal(number, error.GetProperty("sqlErrorNumber").GetInt32());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Procedure_SkippedAndInapplicableSectionsAreNotFailures(bool includeDependencies)
    {
        var card = await OverviewAsync(storage: Denied(262), structure: Denied(229), type: "P",
            includeDependencies: includeDependencies);
        Assert.False(card.GetProperty("incomplete").GetBoolean());
        Assert.Empty(card.GetProperty("unavailableSections").EnumerateArray());
        foreach (var section in new[] { "storage", "columns", "constraints" })
            Assert.Equal(JsonValueKind.Null, card.GetProperty(section).ValueKind);
        Assert.Equal(includeDependencies ? JsonValueKind.Object : JsonValueKind.Null,
            card.GetProperty("dependencies").ValueKind);
    }

    [Fact]
    public async Task OneDeniedDirectionSuppressesTheEntireDependencySection()
    {
        var card = await OverviewAsync(incoming: Denied(229));
        Assert.Equal(JsonValueKind.Null, card.GetProperty("dependencies").ValueKind);
        Assert.DoesNotContain("target", card.GetRawText());
        Assert.DoesNotContain("matched-snippet", card.GetRawText());
        var error = Assert.Single(card.GetProperty("unavailableSections").EnumerateArray());
        Assert.Equal("dependencies", error.GetProperty("section").GetString());
        Assert.Equal(229, error.GetProperty("sqlErrorNumber").GetInt32());
    }

    [Fact]
    public async Task View_StructureDenialStillFailsAfterStorageDenial()
    {
        var failure = Denied(229);
        Assert.Same(failure, await Assert.ThrowsAsync<SqlMcpException>(
            () => OverviewAsync(storage: Denied(262), structure: failure, type: "V")));
    }

    [Theory]
    [InlineData(ErrorCodes.SqlGuardRejected, 229)]
    [InlineData(ErrorCodes.SqlConnectionFailed, null)]
    [InlineData(ErrorCodes.SqlTimeout, -2)]
    [InlineData(ErrorCodes.SqlLockTimeout, 1222)]
    [InlineData(ErrorCodes.SqlServerPermissionRequired, null)]
    [InlineData(ErrorCodes.SqlServerPermissionRequired, 50000)]
    public async Task OtherErrorsPropagateEvenAlongsideDependencyDenial(string code, int? number)
    {
        var failure = new SqlMcpException(code, "failure", sqlErrorNumber: number);
        Assert.Same(failure, await Assert.ThrowsAsync<SqlMcpException>(() => OverviewAsync(storage: failure)));
        Assert.Same(failure, await Assert.ThrowsAsync<SqlMcpException>(
            () => OverviewAsync(outgoing: Denied(229), incoming: failure)));
    }

    [Fact]
    public async Task CancellationWinsOverPermissionDenial()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => OverviewAsync(outgoing: Denied(229), incoming: new OperationCanceledException()));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => OverviewAsync(storage: Denied(262), token: new CancellationToken(true)));
    }
}
