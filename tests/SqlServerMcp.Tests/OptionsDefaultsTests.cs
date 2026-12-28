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
    public void LimitOptions_UseBoundedTimeoutDefaults()
    {
        var limits = new LimitOptions();
        Assert.Equal(60, limits.CommandTimeoutSeconds);
        Assert.Equal(300, limits.MaxCommandTimeoutSeconds);
        Assert.Equal(10, limits.ConnectTimeoutSeconds);
        Assert.Equal(5000, limits.LockTimeoutMs);
    }

    [Theory]
    [InlineData("{}", 60, 300)]
    [InlineData("""{"commandTimeoutSeconds":20,"maxCommandTimeoutSeconds":60}""", 20, 60)]
    [InlineData("""{"maxCommandTimeoutSeconds":30}""", 30, 30)]
    [InlineData("""{"maxCommandTimeoutSeconds":90,"commandTimeoutSeconds":45}""", 45, 90)]
    public void V4RespectsConfiguredTimeouts(string json, int expectedDefault, int expectedCap)
    {
        var config = $$"""{"configVersion":1,"connections":{},"limits":{{json}} }""";
        var limits = V4Config.Parse(System.Text.Encoding.UTF8.GetBytes(config)).Limits;
        Assert.Equal(expectedDefault, limits.CommandTimeoutSeconds);
        Assert.Equal(expectedCap, limits.MaxCommandTimeoutSeconds);
    }

    [Fact]
    public void V4RejectsExplicitTimeoutAboveConfiguredCap()
    {
        var error = Assert.Throws<SqlMcpException>(() => V4Config.Parse(
            """{"configVersion":1,"connections":{},"limits":{"commandTimeoutSeconds":60,"maxCommandTimeoutSeconds":30}}"""u8));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
    }

    [Theory]
    [InlineData(0, 0, 1, 1)]
    [InlineData(80, 10, 80, 80)]
    [InlineData(500, 700, 300, 300)]
    [InlineData(10, 301, 10, 300)]
    public void LimitOptions_NormalizeCommandTimeouts(int timeout, int cap, int expectedTimeout, int expectedCap)
    {
        var limits = new LimitOptions { CommandTimeoutSeconds = timeout, MaxCommandTimeoutSeconds = cap };
        limits.Normalize();
        Assert.Equal(expectedTimeout, limits.CommandTimeoutSeconds);
        Assert.Equal(expectedCap, limits.MaxCommandTimeoutSeconds);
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
