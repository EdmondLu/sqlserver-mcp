using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Runtime;

namespace SqlServerMcp.Tests;

public sealed class TargetSqlExecutorTests
{
    private static ConnectionRegistry Registry(SqlServerRouterTests.Credentials reader)
    {
        var config = SqlServerRouterTests.Parse("""
            {
              "configVersion": 1, "limits": { "connectTimeoutSeconds": 5 },
              "connections": {
                "lab": { "server": "lab.invalid,1433", "credentialId": "shared",
                  "driver": { "encrypt": false, "trustServerCertificate": true, "applicationIntent": "ReadOnly" },
                  "databases": {
                    "AppDb_Dev": { "profile": "guarded-deploy" },
                    "AppDb_Archive": {},
                    "AppDb_Test": { "profile": "module-deploy" }
                  }
                }
              }
            }
            """);
        return new ConnectionRegistry(config, "test.json", reader, ToolResponse.GetSuccessPayloadLengthBytes);
    }

    [Fact]
    public void ConstructionDoesNotReadCredentials()
    {
        var reader = new SqlServerRouterTests.Credentials();
        var registry = Registry(reader);
        Assert.All(registry.Backends, backend => Assert.False(backend.HasMetadata));
        Assert.Equal(0, reader.Reads);
    }

    [Fact]
    public async Task ReadCachesCredentialUntilRefresh()
    {
        var reader = new SqlServerRouterTests.Credentials();
        var registry = Registry(reader);
        var executor = registry.Lookup("lab", "AppDb_Dev").Executor;
        var first = await executor.ReadConnectionStringAsync(default);
        Assert.Same(first, await executor.ReadConnectionStringAsync(default));
        Assert.Equal(1, reader.Reads);
        Assert.Equal(1, executor.CredentialReadCount);

        registry.RefreshCredential("lab");
        Assert.Null(executor.CachedUserName);
        Assert.Equal(first, await executor.ReadConnectionStringAsync(default));
        Assert.Equal(2, reader.Reads);
        Assert.Equal(2, executor.CredentialReadCount);
    }

    [Fact]
    public async Task TargetLookupIsExactAndOnlyObjectQualifiersMayUseBrackets()
    {
        var reader = new SqlServerRouterTests.Credentials();
        var registry = Registry(reader);
        Assert.Throws<SqlMcpException>(() => TestTarget.Create("[AppDb_Dev]"));
        Assert.Throws<SqlMcpException>(() => registry.Lookup("lab", "[AppDb_Dev]"));
        Assert.Throws<SqlMcpException>(() => registry.Lookup("lab", "appdb_dev"));
        Assert.Equal(0, reader.Reads);

        var dev = registry.Lookup("lab", "AppDb_Dev");
        Assert.Equal("AppDb_Dev", dev.Options.ResolveQualifiedObject(null, "dbo", "[appdb_dev].[dbo].[P]").Database);
        Assert.Equal("AppDb_Dev", new SqlConnectionStringBuilder(await dev.Executor.ReadConnectionStringAsync(default)).InitialCatalog);
    }

    [Fact]
    public async Task ConcurrentCatalogsAreFixedAndShareOnlyTheCredentialRead()
    {
        var reader = new SqlServerRouterTests.Credentials();
        var registry = Registry(reader);
        var dev = registry.Lookup("lab", "AppDb_Dev");
        var archive = registry.Lookup("lab", "AppDb_Archive");
        Assert.NotSame(dev.Executor, archive.Executor);
        await Task.WhenAll(Enumerable.Range(0, 64).Select(async i =>
        {
            var backend = i % 2 == 0 ? dev : archive;
            await Task.Yield();
            var cs = new SqlConnectionStringBuilder(await backend.Executor.ReadConnectionStringAsync(default));
            Assert.Equal(i % 2 == 0 ? "AppDb_Dev" : "AppDb_Archive", cs.InitialCatalog);
            Assert.Equal("shared", cs.UserID);
            Assert.Equal("lab.invalid,1433", cs.DataSource);
            Assert.Equal(5, cs.ConnectTimeout);
            Assert.Equal(SqlConnectionEncryptOption.Optional, cs.Encrypt);
            Assert.True(cs.TrustServerCertificate);
        }));
        Assert.Equal(1, reader.Reads);
        Assert.Equal(1, registry.CachedCredentialCount);
        Assert.Throws<SqlMcpException>(() => registry.Lookup("lab", "OtherDb"));
    }

    [Fact]
    public void QualifiersCanConfirmButNeverChangeTheTarget()
    {
        var registry = Registry(new());
        var archive = registry.Lookup("lab", "AppDb_Archive").Options;
        var resolved = archive.ResolveQualifiedObject(null, "dbo", "[AppDb_Archive].[dbo].[sp_test]");
        Assert.Equal(("AppDb_Archive", "dbo", "sp_test"), resolved);
        Assert.Throws<SqlMcpException>(() =>
            archive.ResolveQualifiedObject("AppDb_Test", "dbo", "AppDb_Archive.dbo.sp_test"));
        Assert.Throws<SqlMcpException>(() => archive.ResolveQualifiedObject(null, "dbo", "AppDb_Test.dbo.sp_test"));
    }

    [Fact]
    public async Task DeploymentForcesReadWriteIntentWithoutAlteringReadPool()
    {
        var reader = new SqlServerRouterTests.Credentials();
        var registry = Registry(reader);
        var executor = registry.Lookup("lab", "AppDb_Test").Executor;
        var read = await executor.ReadConnectionStringAsync(default);
        var write = await executor.DeploymentConnectionStringAsync("AppDb_Test", default);
        Assert.Same(read, await executor.ReadConnectionStringAsync(default));
        var regular = new SqlConnectionStringBuilder(read);
        var deployment = new SqlConnectionStringBuilder(write);
        Assert.Equal(ApplicationIntent.ReadOnly, regular.ApplicationIntent);
        Assert.Equal(ApplicationIntent.ReadWrite, deployment.ApplicationIntent);
        Assert.Equal("AppDb_Test", deployment.InitialCatalog);
        Assert.Equal("SqlServerMcp:lab", regular.ApplicationName);
        Assert.Equal("SqlServerMcp:lab Deploy", deployment.ApplicationName);
        Assert.Equal(1, reader.Reads);
        var archive = registry.Lookup("lab", "AppDb_Archive").Executor;
        var denied = await Assert.ThrowsAsync<SqlMcpException>(() =>
            archive.DeploymentConnectionStringAsync("AppDb_Archive", default));
        Assert.Equal(ErrorCodes.DeploymentNotAllowed, denied.ErrorCode);
        Assert.Equal(0, archive.CredentialReadCount);
    }

    [Fact]
    public async Task ReadWriteDriverIntentConfersNoDeploymentOrDataGrant()
    {
        var reader = new SqlServerRouterTests.Credentials();
        var executor = SqlServerRouterTests.Router(reader).Lookup("live", "Test").Executor;
        IWriteConnections writes = executor;
        var cancelled = new CancellationToken(canceled: true);
        foreach (var denied in new Func<Task>[]
        {
            () => writes.OpenInspectionAsync("Test", cancelled),
            () => writes.OpenDeploymentAsync("Test", cancelled),
            () => writes.OpenDataAsync(SqlPermission.Insert, cancelled)
        })
            await Assert.ThrowsAsync<SqlMcpException>(denied);
        Assert.Equal(0, reader.Reads);

        var read = new SqlConnectionStringBuilder(await executor.ReadConnectionStringAsync(default));
        Assert.Equal(ApplicationIntent.ReadWrite, read.ApplicationIntent);
        Assert.Equal("SqlServerMcp:live", read.ApplicationName);
        Assert.Equal(1, reader.Reads);
    }

    [Theory]
    [InlineData(SqlPermission.None)]
    [InlineData(SqlPermission.Select)]
    [InlineData(SqlPermission.Insert | SqlPermission.Update)]
    [InlineData(SqlPermission.Insert | SqlPermission.ViewDefinition)]
    [InlineData(SqlPermission.Execute)]
    [InlineData(SqlPermission.AlterTable)]
    public async Task ExecutorRechecksDataMaskBeforeCredentialAccess(SqlPermission required)
    {
        var reader = new SqlServerRouterTests.Credentials();
        var target = TestTarget.Create(profile: new()
        {
            Permissions = ["SELECT", "INSERT", "ALTER TABLE", "VIEW DEFINITION"]
        });
        IWriteConnections connections = new TargetSqlExecutor(target, reader);
        var failure = await Assert.ThrowsAsync<SqlMcpException>(() =>
            connections.OpenDataAsync(required, new CancellationToken(canceled: true)));
        Assert.Equal(ErrorCodes.SqlGuardRejected, failure.ErrorCode);
        Assert.Equal(0, reader.Reads);
    }
}
