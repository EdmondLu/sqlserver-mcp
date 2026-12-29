using SqlServerMcp.Core;
using SqlServerMcp.Features.LowCode;
using System.Text;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core.Validation;
using SqlServerMcp.Features.Validation;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class ValidationServiceTests : IDisposable
{
    private const string Script = "CREATE OR ALTER PROCEDURE dbo.P AS SELECT 1;";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("validation-");
    private readonly SqlMetadataService _source;
    private string FilePath => Path.Combine(_directory.FullName, "部署.sql");

    public ValidationServiceTests()
    {
        var options = new SqlServerMcpOptions { Server = "offline.invalid", Database = "SampleDb", CredentialTarget = "unused" };
        _source = new SqlMetadataService(options, new SqlConnectionFactory(options, new RejectCredentials()),
            new ReadonlySqlGuard(options), ToolResponse.GetSuccessPayloadLengthBytes);
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class RejectCredentials : IWindowsCredentialReader
    {
        public WindowsCredential ReadGenericCredential(string target) => throw new InvalidOperationException("Unexpected SQL lookup.");
    }

    private static JsonElement Json(object result) => JsonSerializer.SerializeToElement(result, JsonResponse.Options);

    [Fact]
    public async Task StaticFileAndInlineKeepExternalReferencesUnverifiedAndNoTargetIsNotReady()
    {
        const string sql = "SELECT * FROM RemoteDb.dbo.数据;";
        File.WriteAllText(FilePath, sql, Encoding.Unicode);
        var file = Json(await _source.Validation.ValidateTsqlFileAsync(FilePath, "detailed", default));
        var inline = Json(await _source.Validation.ValidateTsqlScriptAsync(sql, FilePath, "summary", default));
        Assert.Equal(inline.GetProperty("scriptSha256").GetString(), file.GetProperty("scriptSha256").GetString());
        Assert.Equal(FilePath, file.GetProperty("source").GetString());
        Assert.Equal("full", file.GetProperty("detailLevel").GetString());
        Assert.Equal("external_unverified", file.GetProperty("references").GetProperty("objects")[0].GetProperty("status").GetString());
        Assert.False(inline.TryGetProperty("references", out _));
        Assert.False(file.GetProperty("executed").GetBoolean());
        Assert.False(file.GetProperty("databaseWritten").GetBoolean());
        var check = Json(await _source.Validation.ValidateDeploymentAsync(FilePath, null, null, false, default));
        Assert.Equal("not_applicable", check.GetProperty("targetComparison").GetProperty("state").GetString());
        Assert.True(check.GetProperty("staticValidationPassed").GetBoolean());
        Assert.False(check.GetProperty("deploymentReady").GetBoolean());
    }

    [Theory]
    [InlineData("equivalent", true)]
    [InlineData("definition_mismatch", false)]
    [InlineData("target_missing", true)]
    [InlineData("inconclusive", false)]
    public async Task TargetCheckUsesConservativeReadinessAndPreservesStaticResults(string state, bool ready)
    {
        File.WriteAllText(FilePath, Script);
        var calls = new List<string>();
        using var token = new CancellationTokenSource();
        var service = new ValidationService(_source, _source.LowCode, (target, ct) =>
        {
            Assert.Equal(token.Token, ct);
            calls.Add($"target:{target.Schema}.{target.Name}");
            return Task.FromResult(new SqlMetadataService.ValidationTarget(
                target.Schema, target.Name, target.Type, state != "target_missing", []));
        }, (schema, name, ct) =>
        {
            Assert.Equal(token.Token, ct);
            calls.Add($"definition:{schema}.{name}");
            if (state == "target_missing") throw new SqlMcpException(ErrorCodes.ObjectNotFound, "Missing.");
            if (state == "inconclusive") throw SqlMetadataService.BuildModuleDefinitionUnavailableException(schema, name, false, null);
            return Task.FromResult(new SqlMetadataService.ModuleDefinitionInfo(schema, name, "procedure",
                "SQL_STORED_PROCEDURE", DateTime.UnixEpoch, DateTime.UnixEpoch, true, false,
                state == "equivalent" ? Script : Script.Replace("SELECT 1", "SELECT 2")));
        });

        var result = Json(await service.ValidateDeploymentAsync(FilePath, "summary", "compact", true, token.Token));
        Assert.Equal(["target:dbo.P", "definition:dbo.P"], calls);
        Assert.True(result.GetProperty("validation").GetProperty("readyToDeploy").GetBoolean());
        Assert.Equal(ready, result.GetProperty("deploymentReady").GetBoolean());
        Assert.Equal(ready, result.GetProperty("readyToDeploy").GetBoolean());
        Assert.False(result.GetProperty("readyToDeployDeprecated").GetBoolean());
        var comparison = result.GetProperty("targetComparison");
        Assert.Equal(state, comparison.GetProperty("state").GetString());
        if (state == "inconclusive")
            Assert.Equal("VIEW DEFINITION", comparison.GetProperty("requiredPermission").GetString());
        if (state == "definition_mismatch")
            Assert.NotEmpty(comparison.GetProperty("diff").GetProperty("hunks").EnumerateArray());
    }

    [Fact]
    public async Task MixedSetChecksEveryTargetFirstThenPreservesOrderWhenFiltering()
    {
        var table = Path.Combine(_directory.FullName, "table.sql");
        var patch = Path.Combine(_directory.FullName, "patch.sql");
        File.WriteAllText(table, "CREATE TABLE dbo.T(id int);");
        File.WriteAllText(patch, "UPDATE dbo.Unconfigured SET Body=N'local' WHERE Id=1;");
        File.WriteAllText(FilePath, Script);
        var error = await Assert.ThrowsAsync<SqlMcpException>(() => _source.Validation.VerifyDeploymentSetAsync(
            [new("T", table)], [new("P", FilePath), new("OtherDb.dbo.P", FilePath)], [], false, false, null, null, default));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
        Assert.StartsWith("modules[1]", error.Message);

        var service = new ValidationService(_source, _source.LowCode, (target, _) => Task.FromResult(
            new SqlMetadataService.ValidationTarget(target.Schema, target.Name, target.Type, true, [])),
            (schema, name, _) => Task.FromResult(new SqlMetadataService.ModuleDefinitionInfo(schema, name, "procedure",
                "SQL_STORED_PROCEDURE", DateTime.UnixEpoch, DateTime.UnixEpoch, true, false, Script)));
        var result = Json(await service.VerifyDeploymentSetAsync(
            [new("T", table + ".missing")],
            [new("[SampleDb].[dbo].[P]", FilePath), new("Q", FilePath + ".missing")],
            [new(patch)], true, true, 50_000, null, default));
        Assert.Equal(4, result.GetProperty("count").GetInt32());
        Assert.Equal(1, result.GetProperty("filteredCount").GetInt32());
        Assert.Equal(1, result.GetProperty("stateCounts").GetProperty("equivalent").GetInt32());
        Assert.Equal("inconclusive", result.GetProperty("deploymentState").GetString());
        var items = result.GetProperty("items");
        Assert.Equal(["table", "module", "config_patch"], items.EnumerateArray().Select(item => item.GetProperty("kind").GetString()));
        Assert.Equal("local_missing", items[0].GetProperty("status").GetString());
        Assert.Equal(2, items[1].GetProperty("deploymentOrder").GetInt32());
        Assert.Equal("target_not_allowlisted", items[2].GetProperty("details").GetProperty("items")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task ModuleProjectionPrecedesBudgetAndKeepsOriginalOrder()
    {
        var modules = Enumerable.Range(1, 20).Select(i => new DeploymentModuleInput($"P{i}", FilePath)).ToArray();
        Task<object> Compare(string[]? fields) =>
            _source.Validation.CompareModulesToFilesAsync(modules, null, false, null, 1, fields, default);
        var bounded = Json(await Compare(null));
        Assert.Equal(512, bounded.GetProperty("maxTotalTokens").GetInt32());
        Assert.Equal("maxTotalTokens", bounded.GetProperty("truncationReason").GetString());
        var returned = bounded.GetProperty("returnedCount").GetInt32();
        Assert.InRange(returned, 1, modules.Length - 1);
        Assert.Equal(modules.Length - returned, bounded.GetProperty("omittedCount").GetInt32());
        var projected = Json(await Compare(["DeploymentOrder", "status"]));
        Assert.False(projected.GetProperty("truncated").GetBoolean());
        Assert.Equal(Enumerable.Range(1, modules.Length), projected.GetProperty("items").EnumerateArray().Select(
            item => item.GetProperty("deploymentOrder").GetInt32()));
        Assert.All(projected.GetProperty("items").EnumerateArray(), item => Assert.False(item.TryGetProperty("filePath", out _)));
    }

    [Fact]
    public async Task InvalidFilesLimitsAndCancellationStopBeforeReadingMetadata()
    {
        var api = _source.Validation;
        var pathError = await Assert.ThrowsAsync<SqlMcpException>(() => api.ValidateTsqlFileAsync("relative.sql", null, default));
        Assert.Equal(ErrorCodes.ConfigInvalid, pathError.ErrorCode);
        using (var file = File.Create(FilePath)) file.SetLength(SqlMetadataService.MaxCompareFileBytes + 1);
        var sizeError = await Assert.ThrowsAsync<SqlMcpException>(() => api.ValidateDeploymentAsync(FilePath, null, null, false, default));
        Assert.Equal(ErrorCodes.ConfigInvalid, sizeError.ErrorCode);
        var tooMany = Enumerable.Repeat(new DeploymentModuleInput("P", FilePath), 100).ToArray();
        var limit = await Assert.ThrowsAsync<SqlMcpException>(() =>
            api.VerifyDeploymentSetAsync([new("T", FilePath)], tooMany, [], false, false, null, null, default));
        Assert.Equal("count=101", limit.Detail);
        File.WriteAllText(FilePath, Script);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            api.VerifyDeploymentSetAsync(null, [new("P", FilePath)], null, false, false, null, null, new CancellationToken(true)));
    }
}
