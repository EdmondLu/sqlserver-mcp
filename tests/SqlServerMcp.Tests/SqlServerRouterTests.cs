using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Features;
using SqlServerMcp.Features.Batch;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Runtime;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class SqlServerRouterTests
{
    internal sealed class Credentials : IWindowsCredentialReader
    {
        public int Reads;
        public WindowsCredential ReadGenericCredential(string target)
        {
            Interlocked.Increment(ref Reads);
            return new(target, "offline-only");
        }
    }

    internal const string Fixture = """
        {
          "configVersion":1,"toolGroups":["core","lowcode","fastreport"],
          "profiles":{"cross":{"permissions":["SELECT","VIEW DEFINITION"],"allowCrossDatabase":true}},
          "connections":{
            "dev":{"server":"dev.invalid","credentialId":"shared","databases":{
              "Test":{"profile":"guarded-deploy"},"History":{"profile":"metadata-only"},"Main":{"profile":"cross"}}},
            "mirror":{"server":"dev.invalid","credentialId":"shared","databases":{"Test":{}}},
            "live":{"server":"live.invalid","credentialId":"reader","driver":{"applicationIntent":"ReadWrite"},
              "databases":{"History":{},"Test":{}}}
          }
        }
        """;

    internal static ConnectionRegistry Router(Credentials? reader = null) =>
        new(Parse(Fixture), Path.GetFullPath("test.json"), reader ?? new Credentials(), ToolResponse.GetSuccessPayloadLengthBytes);

    internal static V4Config Parse(string json) => V4Config.Parse(System.Text.Encoding.UTF8.GetBytes(json));
    private static Dictionary<string, JsonElement> Args(object args)
        => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(args))!;

    [Theory]
    [InlineData("dev", "")]
    [InlineData("", "Test")]
    [InlineData("dev", "Other")]
    [InlineData("dev", "replica:Test")]
    [InlineData("unknown", "Test")]
    [InlineData("Dev", "Test")]
    public void NoImplicitOrPrefixRouting(string connection, string database)
    {
        var registry = Router();
        Assert.Throws<SqlMcpException>(() => registry.Authorize("test_connection", Args(new { connection, database })));
        Assert.Throws<SqlMcpException>(() => registry.Authorize("test_connection", null));
    }

    [Fact]
    public async Task SameServerAndCredentialHaveIndependentPermissionAndPoolIdentities()
    {
        var reader = new Credentials();
        var registry = Router(reader);
        var writable = registry.Lookup("dev", "Test");
        var readOnly = registry.Lookup("mirror", "Test");
        Assert.NotSame(writable, readOnly);
        Assert.NotEqual(writable.Metadata.CursorDatabase, readOnly.Metadata.CursorDatabase);
        Assert.Throws<SqlMcpException>(() => registry.Authorize("deploy_tsql_script",
            Args(new { connection = "mirror", database = "Test", dryRun = true })));
        await Assert.ThrowsAsync<SqlMcpException>(() => readOnly.Executor.DeploymentConnectionStringAsync("Test", default));
        Assert.Equal(0, reader.Reads);
        var strings = await Task.WhenAll(new[] { writable, readOnly }.Select(b => b.Executor.ReadConnectionStringAsync(default)));
        Assert.NotEqual(new SqlConnectionStringBuilder(strings[0]).ApplicationName,
            new SqlConnectionStringBuilder(strings[1]).ApplicationName);
        Assert.Equal(1, reader.Reads);
        Assert.Same(writable, registry.Authorize("deploy_tsql_script", Args(new { connection = "dev", database = "Test" })).Target);
    }

    [Fact]
    public async Task CrossServerDiffReadsEachDefinitionFromItsOwnBackend()
    {
        var router = Router();
        var (left, right) = router.Authorize("compare_modules",
            Args(new { connection = "dev", database = "Test", otherConnection = "live", otherDatabase = "Test" }));
        Assert.NotNull(left);
        Assert.NotNull(right);
        var calls = new List<string>();
        var result = await ModuleCompareServiceTests.CompareWithReaderAsync(
            left.ModuleComparison, right.ModuleComparison, "dbo", "p", "dbo", "p",
            true, null, null, null, default, async (backend, schema, name, ct) =>
            {
                await Task.Yield();
                calls.Add(backend.ConnectionName);
                var value = backend.IsSameTarget(left.ModuleComparison) ? 1 : 2;
                return new ModuleDefinitionInfo(schema, name, "procedure", "SQL_STORED_PROCEDURE",
                    DateTime.UnixEpoch, DateTime.UnixEpoch, true, false, $"CREATE PROCEDURE dbo.p AS SELECT {value};");
            });
        Assert.Equal(new[] { "dev", "live" }, calls);
        var json = JsonSerializer.SerializeToElement(result, JsonResponse.Options);
        Assert.Equal("dev", json.GetProperty("left").GetProperty("connection").GetString());
        Assert.Equal("live", json.GetProperty("right").GetProperty("connection").GetString());
        Assert.False(json.GetProperty("comparison").GetProperty("exactMatch").GetBoolean());
    }

    [Fact]
    public async Task ConcurrentRequestsIsolateSameNameCatalogs()
    {
        var reader = new Credentials();
        var registry = Router(reader);
        await Task.WhenAll(Enumerable.Range(0, 64).Select(async i =>
        {
            var name = i % 2 == 0 ? "dev" : "live";
            var (backend, _) = registry.Authorize("test_connection", Args(new { connection = name, database = "Test" }));
            await Task.Yield();
            Assert.NotNull(backend);
            var cs = new SqlConnectionStringBuilder(await backend.Executor.ReadConnectionStringAsync(default));
            Assert.Equal("Test", cs.InitialCatalog);
            Assert.Equal(name == "dev" ? "shared" : "reader", cs.UserID);
            Assert.Equal(name + ".invalid", cs.DataSource);
            Assert.Throws<SqlMcpException>(() => backend.Options.ResolveQualifiedObject(null, null, "History.dbo.P"));
        }));
        Assert.Equal(2, reader.Reads);
    }

    [Theory]
    [InlineData("SELECT * FROM Test.dbo.T", true)]
    [InlineData("SELECT * FROM History.dbo.T", false)]
    [InlineData("SELECT OtherDb.dbo.f(2)", false)]
    [InlineData("SELECT * FROM OtherDb.dbo.T", false)]
    [InlineData("SELECT * FROM ServerName.Test.dbo.T", false)]
    [InlineData("SELECT * FROM OPENQUERY(Remote, 'SELECT 1')", false)]
    public void CrossDatabaseChecksTargetPolicy(string sql, bool allowed)
    {
        var guard = new ReadonlySqlGuard(Router().Lookup("dev", "Main").Options);
        if (allowed) guard.ValidateReadonlyQuery(sql);
        else Assert.Throws<SqlMcpException>(() => guard.ValidateReadonlyQuery(sql));
    }

    [Fact]
    public async Task BatchRejectsInvalidLastItemBeforeCredentials()
    {
        var credentials = new Credentials();
        var api = Router(credentials).Lookup("dev", "Test").Metadata;
        foreach (var last in new MetadataBatchRequest[]
        {
            new("describe_table",Name:"History.dbo.Orders"), new("find_column"), new("bad"),
            new("verify_config_patch_file",FilePath:"test.sql"), new("compare_table_to_file", Name:"T"),
            new("get_indexes",Schema:"Other.dbo",Name:"T")
        })
        {
            var ex = await Assert.ThrowsAsync<SqlMcpException>(() =>
                api.Batch.BatchMetadataAsync([new("describe_table", Name: "Test.dbo.Orders"), last], default));
            Assert.Contains("requests[1]", ex.Message);
        }
        Assert.Equal(0, credentials.Reads);
    }

    [Theory]
    [InlineData("\"configVersion\":1", "\"configVersion\":2")]
    [InlineData("\"configVersion\":1", "\"configVersion\":1,\"configVersion\":1")]
    [InlineData("\"shared\"", "\"bad/id\"")]
    [InlineData("\"profiles\":{", "\"profiles\":{\"ReadOnly\":{},")]
    [InlineData("\"profile\":\"cross\"", "\"profile\":\"typo\"")]
    [InlineData("\"allowCrossDatabase\":true", "\"allowCrossDatabase\":true,\"password\":\"synthetic\"")]
    [InlineData("\"Test\":{}", "\"Test\":{},\"test\":{}")]
    [InlineData("\"Test\":{}", "\"master\":{}")]
    [InlineData("\"SELECT\",\"VIEW DEFINITION\"", "\"EXECUTE\"")]
    [InlineData("\"SELECT\",\"VIEW DEFINITION\"", "\"unknown\"")]
    public void InvalidConfigurationFailsClosed(string before, string after) =>
        Assert.Throws<SqlMcpException>(() => Parse(Fixture.Replace(before, after)));

    [Fact]
    public void EveryFlagHasADistinctNonOverlappingBit()
    {
        Assert.Equal(16, DatabasePolicy.Names.Count);
        Assert.Equal(16, DatabasePolicy.Names.Values.Distinct().Count());
        foreach (var (name, flag) in DatabasePolicy.Names)
        {
            var policy = new DatabasePolicy("custom", new PermissionProfile
            { Permissions = [name], AllowedProcedures = ["dbo.P"] }, []);
            Assert.Equal(flag, policy.Permissions);
            Assert.True(System.Numerics.BitOperations.IsPow2((int)flag));
        }
    }
}
