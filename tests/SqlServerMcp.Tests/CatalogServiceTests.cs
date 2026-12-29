using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Features;
using SqlServerMcp.Features.Catalog;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class CatalogServiceTests
{
    private sealed class OfflineReader : IWindowsCredentialReader
    {
        public int Reads;
        public WindowsCredential ReadGenericCredential(string target)
        {
            Interlocked.Increment(ref Reads);
            throw new SqlMcpException(ErrorCodes.CredentialNotFound, "Offline fixture.");
        }
    }

    [Fact]
    public async Task InvalidProfilesAndSearchOptionsFailBeforeReads()
    {
        var reader = new OfflineReader();
        var source = new SqlBackend(new SqlServerMcpOptions
        {
            Server = "catalog.invalid", Database = "Test", CredentialTarget = "unused"
        }, reader, ToolResponse.GetSuccessPayloadLengthBytes).Metadata;
        await Assert.ThrowsAsync<SqlMcpException>(() =>
            source.Catalog.ProfileColumnAsync("dbo", "T", "A.B", "json", 2, default));
        await Assert.ThrowsAsync<SqlMcpException>(() =>
            source.Catalog.ProfileColumnAsync("dbo", "T", "Body", "xml", 2, default));
        await Assert.ThrowsAsync<SqlMcpException>(() =>
            source.Catalog.SearchSqlModulesAsync("  ", null, null, null, default));
        await Assert.ThrowsAsync<SqlMcpException>(() =>
            source.Catalog.SearchSqlModulesAsync("value", null, 1, "bad", default));

        var exact = source.EncodeCursor(1, CatalogService.FindColumnFingerprint("ID", true));
        await Assert.ThrowsAsync<SqlMcpException>(() => source.Catalog.FindColumnAsync("ID", false, 1, exact, default));
        Assert.Equal(0, reader.Reads);
        var error = await Assert.ThrowsAsync<SqlMcpException>(() => source.Catalog.FindColumnAsync("ID", true, 1, exact, default));
        Assert.Equal(ErrorCodes.CredentialNotFound, error.ErrorCode);
        Assert.Equal(1, reader.Reads);
    }

    [Fact]
    public void ObjectScanDefersPartialLastGroupAndAdvancesByCompleteObjects()
    {
        var source = SqlServerRouterTests.Router().Lookup("dev", "Test").Metadata;
        var filter = CatalogService.BuildFindObjectsFilter(" x ", ["table"], null, null);
        var first = new SqlMetadataService.ObjectMatchRow(1, "dbo", "T", "U", "USER_TABLE",
            null, null, default, default, "X", true, false, false, true, false);
        var partial = first with { ObjectId = 2, ObjectName = "T2" };
        var rows = new[] { first, first with { ColumnName = "x" } }
            .Concat(Enumerable.Repeat(partial, SqlMetadataService.FindObjectsScanLimit - 1)).ToArray();
        var page = JsonSerializer.SerializeToElement(source.Catalog.BuildFindObjectsPage(rows, filter, 4, null, 0),
            JsonResponse.Options);
        Assert.True(page.GetProperty("scanTruncated").GetBoolean());
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal("T", item.GetProperty("name").GetString());
        Assert.Equal("X", Assert.Single(item.GetProperty("matchedColumns").EnumerateArray()).GetString());
        Assert.Equal(1, source.DecodeCursor(page.GetProperty("nextCursor").GetString(), filter.Fingerprint));
        Assert.Equal("x", page.GetProperty("nextRequest").GetProperty("keyword").GetString());
    }
}
