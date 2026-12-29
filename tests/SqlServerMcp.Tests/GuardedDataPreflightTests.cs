using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Features.Writes;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Runtime;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class GuardedDataPreflightTests
{
    private static SqlMetadataService Service(PermissionProfile profile) =>
        new SqlBackend(TestTarget.Create(profile: profile), new NoCredentials(), ToolResponse.GetSuccessPayloadLengthBytes).Metadata;

    private sealed class NoCredentials : IWindowsCredentialReader
    {
        public WindowsCredential ReadGenericCredential(string target)
            => throw new InvalidOperationException("Preflight must complete before looking up a credential.");
    }

    private static readonly PermissionProfile Profile = new()
    {
        Permissions = ["INSERT", "EXECUTE"],
        AllowedProcedures = ["demo.Seed"]
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyPolicyFailsClosedForBothOperations(bool preview)
    {
        var service = Service(new PermissionProfile());
        var write = await Assert.ThrowsAsync<SqlMcpException>(() =>
            service.GuardedData.ExecuteDmlAsync("INSERT dbo.Sample DEFAULT VALUES", preview, default));
        var call = await Assert.ThrowsAsync<SqlMcpException>(() =>
            service.GuardedData.ExecuteProcedureAsync("demo.Seed", null, preview, default));
        Assert.Equal(ErrorCodes.SqlGuardRejected, write.ErrorCode);
        Assert.Equal(ErrorCodes.SqlGuardRejected, call.ErrorCode);
    }

    [Theory]
    [InlineData("INSERT dbo.Sample SELECT 1", true)]
    [InlineData("INSERT dbo.Sample VALUES (1); DELETE dbo.Sample WHERE Id = 1", false)]
    [InlineData("INSERT dbo.Sample VALUES (1); INSERT OtherDb.dbo.Sample VALUES (2)", true)]
    [InlineData("INSERT dbo.Sample VALUES (1); EXEC demo.Seed", false)]
    public async Task PreflightsEntireBatchBeforeOpeningConnection(string sql, bool dryRun)
    {
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            Service(Profile).GuardedData.ExecuteDmlAsync(sql, dryRun, default));
        Assert.Equal(ErrorCodes.SqlGuardRejected, error.ErrorCode);
    }

    [Theory]
    [InlineData("demo.Other", "{}", true, ErrorCodes.SqlGuardRejected)]
    [InlineData("OtherDb.demo.Seed", "{}", false, ErrorCodes.SqlGuardRejected)]
    [InlineData("demo.Seed", """{"Id":1,"@Id":2}""", false, ErrorCodes.SqlParameterMismatch)]
    [InlineData("demo.Seed", """{"Id":{"type":"int","value":"1"}}""", true, ErrorCodes.SqlParameterMismatch)]
    public async Task ProcedureAndArgumentsCheckedBeforeOpeningConnection(
        string procedure, string json, bool rollbackOnly, string code)
    {
        var parameters = JsonSerializer.Deserialize<JsonElement>(json);
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            Service(Profile).GuardedData.ExecuteProcedureAsync(procedure, parameters, rollbackOnly, default));
        Assert.Equal(code, error.ErrorCode);
    }

    [Fact]
    public async Task ProcedureInputCountHonorsTheServerLimitBeforeOpeningConnection()
    {
        var inputs = Enumerable.Range(1, 2100).ToDictionary(i => $"p{i}", i => i);
        var valid = GuardedDataProcedure.Authorize("demo.Seed", JsonSerializer.SerializeToElement(inputs), TestTarget.Create(profile: Profile).Policy);
        Assert.Equal(2100, valid.Parameters.Length);

        inputs.Add("extra", 0);
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            Service(Profile).GuardedData.ExecuteProcedureAsync("demo.Seed", JsonSerializer.SerializeToElement(inputs), false, default));
        Assert.Equal(ErrorCodes.SqlParameterMismatch, error.ErrorCode);
    }

    [Fact]
    public async Task SyntaxErrorReportsLocationWithoutEchoingTheStatement()
    {
        const string sql = "INSERT dbo.Sample VALUES (1);\nINSERT dbo.Sample VALUES (N'sample-marker'";
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            Service(Profile).GuardedData.ExecuteDmlAsync(sql, true, default));
        Assert.Equal(ErrorCodes.SqlParseFailed, error.ErrorCode);
        Assert.Equal(2, error.LineNumber);
        Assert.DoesNotContain("sample-marker", error.Message + error.Detail);
    }

    [Fact]
    public async Task AlreadyCancelledRequestsNeverReachTheExecutor()
    {
        var token = new CancellationToken(canceled: true);
        var service = Service(Profile);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GuardedData.ExecuteDmlAsync("INSERT dbo.Sample VALUES (1)", false, token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GuardedData.ExecuteProcedureAsync("demo.Seed", null, false, token));
    }
}
