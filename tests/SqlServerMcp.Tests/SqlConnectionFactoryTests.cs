using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Tests;

public sealed class SqlConnectionFactoryTests
{
    [Fact]
    public void Constructor_DoesNotReadCredential()
    {
        var credentialReader = new FakeCredentialReader();

        _ = new SqlConnectionFactory(CreateOptions(), credentialReader);

        Assert.Equal(0, credentialReader.ReadCount);
    }

    [Fact]
    public async Task GetConnectionString_CachesCredentialUntilReload()
    {
        var credentialReader = new FakeCredentialReader();
        var factory = new SqlConnectionFactory(CreateOptions(), credentialReader);

        var first = await factory.GetConnectionStringAsync(CancellationToken.None);
        var second = await factory.GetConnectionStringAsync(CancellationToken.None);

        Assert.Equal(first, second);
        Assert.Equal(1, credentialReader.ReadCount);
        Assert.Equal(1, factory.CredentialReadCount);

        factory.Reload();
        var third = await factory.GetConnectionStringAsync(CancellationToken.None);

        Assert.Equal(first, third);
        Assert.Equal(2, credentialReader.ReadCount);
        Assert.Equal(2, factory.CredentialReadCount);
    }

    [Fact]
    public async Task StandaloneSingleCatalogNormalizesBracketsBeforeBinding()
    {
        var options = new SqlServerMcpOptions
        {
            Server = "test.invalid", Database = "[SampleDb]", CredentialTarget = "sqlserver-mcp/SampleDb"
        };
        var factory = new SqlConnectionFactory(options, new FakeCredentialReader());
        Assert.Equal("SampleDb", factory.CurrentDatabase);
        Assert.Contains("Initial Catalog=SampleDb;", await factory.GetConnectionStringAsync(default));
    }

    [Fact]
    public async Task UseDatabase_SwitchesCatalogAndReusesSingleCredentialRead()
    {
        var credentialReader = new FakeCredentialReader();
        var options = new SqlServerMcpOptions
        {
            Server = "localhost,1433",
            Database = "AppDb_Dev",
            AllowedDatabases = ["AppDb_Dev", "AppDb_Archive", "AppDb_Test"],
            CredentialTarget = "sqlserver-mcp/SampleDb"
        };
        var factory = new SqlConnectionFactory(options, credentialReader);

        var defaultConn = await factory.GetConnectionStringAsync(CancellationToken.None);
        string archiveConn;
        using (factory.UseDatabase("AppDb_Archive"))
        {
            Assert.Equal("AppDb_Archive", factory.CurrentDatabase);
            archiveConn = await factory.GetConnectionStringAsync(CancellationToken.None);
        }

        Assert.Equal("AppDb_Dev", factory.CurrentDatabase);
        Assert.Contains("Initial Catalog=AppDb_Dev;", defaultConn);
        Assert.Contains("Initial Catalog=AppDb_Archive;", archiveConn);
        Assert.Equal(1, credentialReader.ReadCount);
        Assert.Equal(1, factory.CredentialReadCount);
        Assert.Throws<SqlMcpException>(() => factory.UseDatabase("OtherDb"));
    }

    [Fact]
    public void ResolveQualifiedObject_SupportsThreePartAndBracketedNames()
    {
        var options = new SqlServerMcpOptions
        {
            Server = "localhost,1433",
            Database = "AppDb_Dev",
            AllowedDatabases = ["AppDb_Dev", "AppDb_Archive", "AppDb_Test"],
            CredentialTarget = "sqlserver-mcp/SampleDb"
        };

        var resolved = options.ResolveQualifiedObject(null, "dbo", "[AppDb_Archive].[dbo].[sp_test]");
        Assert.Equal("AppDb_Archive", resolved.Database);
        Assert.Equal("dbo", resolved.Schema);
        Assert.Equal("sp_test", resolved.Name);

        Assert.Throws<SqlMcpException>(() =>
            options.ResolveQualifiedObject("AppDb_Test", "dbo", "AppDb_Archive.dbo.sp_test"));
    }

    [Fact]
    public async Task GetReadWriteConnectionString_ForcesReadWriteIntentWithoutAlteringReadOnlyPool()
    {
        var credentialReader = new FakeCredentialReader();
        var options = new SqlServerMcpOptions
        {
            Server = "localhost,1433",
            Database = "AppDb_Dev",
            AllowedDatabases = ["AppDb_Dev", "AppDb_Archive", "AppDb_Test"],
            CredentialTarget = "sqlserver-mcp/SampleDb",
            Connection = new ConnectionOptions
            {
                Encrypt = false,
                TrustServerCertificate = true,
                ApplicationIntent = "ReadOnly"
            },
            Deployment = new DeploymentOptions
            {
                AllowModuleDeployment = true,
                WritableDatabases = ["AppDb_Dev", "AppDb_Test"]
            }
        };
        options.Deployment.NormalizeAndValidate(Path.GetTempPath(), options.GetEffectiveAllowedDatabases(), false);
        var factory = new SqlConnectionFactory(options, credentialReader);

        var readOnlyConn = await factory.GetConnectionStringAsync("AppDb_Dev", CancellationToken.None);
        var readWriteConn = await factory.GetReadWriteConnectionStringAsync("AppDb_Test", CancellationToken.None);

        Assert.Contains("Application Intent=ReadOnly", readOnlyConn);
        Assert.Contains("Initial Catalog=AppDb_Test", readWriteConn);
        Assert.Contains("Application Intent=ReadWrite", readWriteConn);
        Assert.Contains("Application Name=\"Codex SqlServerMcp Deploy\"", readWriteConn);
        Assert.Equal(1, credentialReader.ReadCount);

        var archiveEx = await Assert.ThrowsAsync<SqlMcpException>(() =>
            factory.GetReadWriteConnectionStringAsync("AppDb_Archive", CancellationToken.None));
        Assert.Equal(ErrorCodes.DeploymentNotAllowed, archiveEx.ErrorCode);
    }

    private static SqlServerMcpOptions CreateOptions()
    {
        return new SqlServerMcpOptions
        {
            Server = "localhost,1433",
            Database = "SampleDb",
            CredentialTarget = "sqlserver-mcp/SampleDb",
            Limits = new LimitOptions { ConnectTimeoutSeconds = 5 },
            Connection = new ConnectionOptions
            {
                Encrypt = false,
                TrustServerCertificate = true,
                ApplicationIntent = "ReadOnly"
            }
        };
    }

    private sealed class FakeCredentialReader : IWindowsCredentialReader
    {
        public int ReadCount { get; private set; }

        public WindowsCredential ReadGenericCredential(string target)
        {
            ReadCount++;
            Assert.Equal("sqlserver-mcp/SampleDb", target);
            return new WindowsCredential("readonly_user", "fake-password");
        }
    }
}
