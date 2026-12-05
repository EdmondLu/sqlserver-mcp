using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Tests;

public sealed class OptionsDefaultsTests
{
    [Fact]
    public void ConnectionOptions_UseSecureDefaults()
    {
        var options = new ConnectionOptions();

        Assert.True(options.Encrypt);
        Assert.False(options.TrustServerCertificate);
        Assert.Equal("ReadOnly", options.ApplicationIntent);
    }

    [Fact]
    public void LoggingOptions_DoNotLogSqlByDefault()
    {
        var options = new LoggingOptions();

        Assert.False(options.LogSql);
    }

    [Fact]
    public void TextSearchOptions_HaveNoTargetsByDefault()
    {
        var options = new TextSearchOptions();

        Assert.Empty(options.Targets);
        Assert.Equal(240, options.SnippetLength);
    }

    [Fact]
    public void CompareOptions_NormalizeRepoExcludePatterns()
    {
        var options = new CompareOptions
        {
            RepoExcludePatterns = [" backup\\** ", "backup/**", "", "domain2/**"]
        };

        options.Normalize();

        Assert.Equal(["backup/**", "domain2/**"], options.RepoExcludePatterns);
    }

    [Fact]
    public void LimitOptions_ProvideBoundedLobDefaults()
    {
        var options = new LimitOptions();

        Assert.Equal(50, options.MaxLobMb);
        Assert.Equal(262_144, options.MaxLobChunkSize);

        options.MaxLobMb = int.MaxValue;
        options.MaxLobChunkSize = int.MaxValue;
        options.Normalize();

        Assert.Equal(512, options.MaxLobMb);
        Assert.Equal(1_048_576, options.MaxLobChunkSize);
    }

    [Fact]
    public void DeploymentOptions_AreDisabledByDefaultAndEnforceDatabaseWhitelist()
    {
        var defaults = new DeploymentOptions();
        Assert.False(defaults.AllowModuleDeployment);
        Assert.False(defaults.AllowAdditiveTableDdl);
        Assert.Empty(defaults.WritableDatabases);
        Assert.False(defaults.IsEnabled);

        var options = new SqlServerMcpOptions
        {
            Server = "localhost,1433",
            Database = "AppDb_Dev",
            AllowedDatabases = ["AppDb_Dev", "AppDb_Archive", "AppDb_Test"],
            CredentialTarget = "sqlserver-mcp/AppDb_Dev",
            Deployment = new DeploymentOptions
            {
                AllowModuleDeployment = true,
                WritableDatabases = ["[AppDb_Dev]", "AppDb_Test"]
            }
        };
        options.Deployment.NormalizeAndValidate(Path.GetTempPath(), options.GetEffectiveAllowedDatabases(), false);

        Assert.Equal("AppDb_Dev", options.ResolveWritableDatabase("AppDb_Dev"));
        Assert.Equal("AppDb_Test", options.ResolveWritableDatabase("[appdb_test]"));
        var exSnap = Assert.Throws<SqlMcpException>(() => options.ResolveWritableDatabase("AppDb_Archive"));
        Assert.Equal(ErrorCodes.DeploymentNotAllowed, exSnap.ErrorCode);
        Assert.Throws<SqlMcpException>(() => options.ResolveWritableDatabase(null));
    }

    [Fact]
    public void ResponseOptions_DefaultToContentJsonAndRejectUnknownFormats()
    {
        var defaults = new ResponseOptions();
        Assert.Equal(ResponseOptions.ContentJson, defaults.Format);

        var dual = new ResponseOptions { Format = " DUAL " };
        dual.Normalize();
        Assert.Equal(ResponseOptions.Dual, dual.Format);

        var structured = new ResponseOptions { Format = "Structured_Only" };
        structured.Normalize();
        Assert.Equal(ResponseOptions.StructuredOnly, structured.Format);

        var invalid = new ResponseOptions { Format = "xml" };
        var ex = Assert.Throws<SqlMcpException>(() => invalid.Normalize());
        Assert.Equal(ErrorCodes.ConfigInvalid, ex.ErrorCode);
    }
}
