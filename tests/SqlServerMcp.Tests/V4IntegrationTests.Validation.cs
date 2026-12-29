using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Tests;

public sealed partial class V4IntegrationTests
{
    [Fact]
    public async Task BatchAndDeploymentSetDoNotCompareOtherCatalogsAsTheSelectedDatabase()
    {
        var module = Path.Combine(_directory.FullName, "module.sql");
        var table = Path.Combine(_directory.FullName, "table.sql");
        File.WriteAllText(module, "USE OtherDb;\nGO\nCREATE PROC dbo.P AS SELECT 1;");
        File.WriteAllText(table, "CREATE TABLE dbo.T(id int); USE OtherDb; CREATE INDEX IX ON dbo.T(id);");
        var batch = await Call("batch_metadata", new
        {
            connection = "dev", database = "Test",
            requests = new[]
            {
                new { operation = "compare_module_to_file", name = "P", filePath = module },
                new { operation = "compare_table_to_file", name = "T", filePath = table }
            }
        });
        Assert.Equal(2, batch.GetProperty("failed").GetInt32());
        Assert.All(batch.GetProperty("items").EnumerateArray(), item =>
            Assert.Contains("target_conflict", item.GetProperty("error").GetProperty("message").GetString()));
        var set = await Call("verify_deployment_set", new
        {
            connection = "dev", database = "Test", onlyMismatches = false,
            tables = new[] { new { name = "T", filePath = table } },
            modules = new[] { new { name = "P", filePath = module } }
        });
        Assert.Equal(2, set.GetProperty("items").GetArrayLength());
        Assert.All(set.GetProperty("items").EnumerateArray(), item =>
        {
            Assert.Equal("inconclusive", item.GetProperty("deploymentState").GetString());
            Assert.Contains("target_conflict", item.GetRawText());
        });
        Assert.Equal(0, _reader.Count);
    }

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
