using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Tests;

public sealed partial class V4IntegrationTests
{
    [Fact]
    public async Task DeploymentPatchAuthorizationPrecedesAnyItemReadAndEmptyPatchesNeedOnlyMetadata()
    {
        var file = Path.Combine(_directory.FullName, "P.sql");
        File.WriteAllText(file, "CREATE OR ALTER PROCEDURE dbo.P AS SELECT 1;");
        var denied = await Call("verify_deployment_set", new
        {
            connection = "dev", database = "History",
            modules = new[] { new { name = "P", filePath = file } },
            configPatches = new[] { new { filePath = file } }
        }, true);
        Assert.Equal(ErrorCodes.SqlGuardRejected, denied.GetProperty("errorCode").GetString());
        Assert.Equal(0, _reader.Count);

        var result = await Call("verify_deployment_set", new
        {
            connection = "dev", database = "History",
            modules = new[] { new { name = "History.dbo.P", filePath = file + ".missing" } },
            configPatches = Array.Empty<object>()
        });
        var item = Assert.Single(result.GetProperty("items").EnumerateArray());
        Assert.Equal("History", item.GetProperty("database").GetString());
        Assert.Equal("local_missing", item.GetProperty("status").GetString());
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task ValidateTsqlDistinguishesScriptFileAndTargetChecksBeforeMetadata()
    {
        var path = Path.Combine(_directory.FullName, "check.sql");
        File.WriteAllText(path, "SELECT 1;");
        var inline = await Call("validate_tsql", new { connection = "dev", database = "History", script = "SELECT 1;" });
        var file = await Call("validate_tsql", new { connection = "dev", database = "History", filePath = path });
        var check = await Call("validate_tsql", new { connection = "dev", database = "History", filePath = path, targetCheck = true });
        Assert.Equal(inline.GetProperty("scriptSha256").GetString(), file.GetProperty("scriptSha256").GetString());
        Assert.Equal(path, file.GetProperty("source").GetString());
        Assert.Equal("not_applicable", check.GetProperty("targetComparison").GetProperty("state").GetString());
        var invalid = await Call("validate_tsql", new { connection = "dev", database = "History", script = "SELECT 1;", targetCheck = true }, true);
        Assert.Equal(ErrorCodes.ConfigInvalid, invalid.GetProperty("errorCode").GetString());
        Assert.Equal(0, _reader.Count);
    }
}
