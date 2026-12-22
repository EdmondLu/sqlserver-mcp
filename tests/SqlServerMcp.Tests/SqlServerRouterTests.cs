using System.Text.Json;
using Microsoft.Data.SqlClient;
using ModelContextProtocol.Protocol;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class SqlServerRouterTests
{
    private sealed class Credentials : IWindowsCredentialReader
    {
        public WindowsCredential ReadGenericCredential(string target) => new(target, "offline-only");
    }

    private static SqlServerMcpOptions Primary() => new()
    {
        Server = "dev.invalid",
        Database = "Dev",
        AllowedDatabases = ["Test", "Archive"],
        CredentialTarget = "dev-account",
        Deployment = new() { AllowModuleDeployment = true, WritableDatabases = ["Dev", "Test"] }
    };

    private static SqlServerMcpOptions Secondary(string server = "live.invalid", string database = "Live") => new()
    {
        Server = server,
        Database = database,
        AllowedDatabases = ["History"],
        CredentialTarget = "reader",
        Connection = new() { ApplicationIntent = "ReadWrite" }
    };

    private static SqlServerMcpOptions Replica(string prefix = "replica") => new()
    {
        Server = "replica.invalid",
        Database = "Live",
        AllowedDatabases = ["History"],
        CredentialTarget = "reader",
        RoutePrefix = prefix
    };

    private static SqlServerRouter Router() => new(Primary(), [Secondary()], new Credentials());

    private static Dictionary<string, JsonElement> Args(object args)
        => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(args))!;

    [Theory]
    [InlineData("")]
    [InlineData("replica:")]
    [InlineData("replica db")]
    [InlineData("123")]
    [InlineData("replica.invalid")]
    public void RejectsInvalidPrefix(string prefix)
        => Assert.Throws<SqlMcpException>(() => new SqlServerRouter(Primary(), [Replica(prefix)], new Credentials()));

    [Fact]
    public void RejectsDefaultPrefixAndDuplicateAliases()
    {
        Assert.Throws<SqlMcpException>(() => new SqlServerRouter(Replica(), [], new Credentials()));
        Assert.Throws<SqlMcpException>(() => new SqlServerRouter(Primary(), [Replica(), Replica("REPLICA")], new Credentials()));
        Assert.Throws<SqlMcpException>(() => new SqlServerRouter(Primary(), [Secondary(database: "Replica:live"), Replica()], new Credentials()));
    }

    [Fact]
    public async Task SameNameReplicaUsesPhysicalCatalogAndSharedCredentialButDistinctCachesAndCursors()
    {
        var router = new SqlServerRouter(Primary(), [Secondary(), Replica()], new Credentials());
        Assert.Contains("replica:History", router.Instructions);
        var args = Args(new { database = "[RePlIcA:hIsToRy]", sql = "SELECT 'replica:History'" });
        var (target, _) = router.Resolve("run_readonly_query", args);
        var mapped = SqlServerRouter.PhysicalArguments(args, target, null);
        Assert.Equal("History", mapped["database"].GetString());
        Assert.Equal("[RePlIcA:hIsToRy]", args["database"].GetString());
        Assert.Equal(args["sql"].GetString(), mapped["sql"].GetString());
        var live = router.Resolve("run_readonly_query", Args(new { database = "History" })).Target;
        Assert.Equal("live.invalid", live.Options.Server);
        Assert.NotSame(target.Metadata, live.Metadata);
        using var scope = target.Connections.UseDatabase("History");
        using var other = live.Connections.UseDatabase("History");
        Assert.Equal("replica:History", target.Metadata.CursorDatabase);
        Assert.Equal("History", live.Metadata.CursorDatabase);
        var conn = new SqlConnectionStringBuilder(await target.Connections.GetConnectionStringAsync(default));
        Assert.Equal("replica.invalid", conn.DataSource);
        Assert.Equal("History", conn.InitialCatalog);
        Assert.Equal(live.Options.CredentialTarget, conn.UserID);
        Assert.Equal(ApplicationIntent.ReadOnly, conn.ApplicationIntent);
        Assert.Equal(0, live.Connections.CredentialReadCount);
        Assert.Same(router.Default, router.Resolve("health_check", null).Target);
    }

    [Theory]
    [InlineData("Live", "replica:Live")]
    [InlineData("replica:Live", "Live")]
    public void ComparisonKeepsSameNameEndpointsDistinct(string first, string second)
    {
        var router = new SqlServerRouter(Primary(), [Secondary(), Replica()], new Credentials());
        var args = Args(new { database = first, otherDatabase = second });
        var (left, right) = router.Resolve("compare_modules", args);
        Assert.NotNull(right);
        Assert.NotSame(left, right);
        var mapped = SqlServerRouter.PhysicalArguments(args, left, right);
        Assert.Equal("Live", mapped["database"].GetString());
        Assert.Equal("Live", mapped["otherDatabase"].GetString());
        Assert.Equal(first, left.Options.DatabaseRoute("Live"));
        Assert.Equal(second, right.Options.DatabaseRoute("Live"));
    }

    [Fact]
    public void ReplicaCannotDeployOrFallBackToAnotherServer()
    {
        var router = new SqlServerRouter(Primary(), [Secondary(), Replica()], new Credentials());
        var args = Args(new { database = "replica:History", dryRun = true });
        var ex = Assert.Throws<SqlMcpException>(() => router.Resolve("deploy_tsql_script", args));
        Assert.Equal(ErrorCodes.DeploymentNotAllowed, ex.ErrorCode);
        var rejected = router.ErrorContext(args);
        Assert.Equal("replica.invalid", rejected.Options.Server);
        Assert.Equal(0, rejected.Connections.CredentialReadCount);
        foreach (var name in new[] { "replica:Dev", "replica:", "typo:Live", "replica:replica:Live" })
        {
            Assert.Throws<SqlMcpException>(() => router.Resolve("health_check", Args(new { database = name })));
        }
    }

    [Fact]
    public void MultipleConfigFlagsAreExplicitAndRepeatable()
    {
        string[] args = ["--read-only-config", "first.json", "--config", "dev.json", "--read-only-config", "second.json"];
        Assert.Equal(Path.GetFullPath("dev.json"), CommandLineOptions.GetConfigPath(args));
        Assert.Equal(new[] { Path.GetFullPath("first.json"), Path.GetFullPath("second.json") },
            CommandLineOptions.GetReadOnlyConfigPaths(args));
        Assert.Throws<ArgumentException>(() => CommandLineOptions.GetReadOnlyConfigPaths(["--read-only-config"]).ToArray());
    }

    [Fact]
    public void RejectsAmbiguousNamesWritableSecondaryAndDeploymentServerReuse()
    {
        Assert.Throws<SqlMcpException>(() => new SqlServerRouter(Primary(), [Secondary(database: "[tEST]")], new Credentials()));
        Assert.Throws<SqlMcpException>(() => new SqlServerRouter(Primary(), [Secondary("DEV.invalid")], new Credentials()));
        var secondary = Secondary();
        secondary.Deployment.WritableDatabases = ["Live"];
        Assert.Throws<SqlMcpException>(() => new SqlServerRouter(Primary(), [secondary], new Credentials()));
        secondary.Deployment.WritableDatabases = [];
        secondary.Deployment.AllowModuleDeployment = true;
        Assert.Throws<SqlMcpException>(() => new SqlServerRouter(Primary(), [secondary], new Credentials()));
    }

    [Fact]
    public void RoutesOnlyByTopLevelExplicitNameAndRejectsInvalidTargets()
    {
        var router = Router();
        Assert.Same(router.Default, router.Resolve("run_readonly_query", Args(new { sql = "SELECT * FROM Live.dbo.t" })).Target);
        Assert.Same(router.Default, router.Resolve("batch_metadata", Args(new { requests = new[] { new { database = "Live" } } })).Target);
        Assert.Equal("live.invalid", router.Resolve("health_check", Args(new { database = " [hIsToRY] " })).Target.Options.Server);
        Assert.Throws<SqlMcpException>(() => router.Resolve("health_check", Args(new { database = "unknown" })));
        Assert.Throws<SqlMcpException>(() => router.Resolve("health_check", Args(new { database = 7 })));
        Assert.Throws<SqlMcpException>(() => router.Resolve("health_check", Args(new { database = " " })));
        Assert.Same(router.Default, router.Resolve("health_check", null).Target);
    }

    [Theory]
    [InlineData("Live")]
    [InlineData("[History]")]
    [InlineData("Archive")]
    public async Task DeploymentCannotReachReadOnlyTargetsEvenForDryRun(string db)
    {
        var router = Router();
        var ex = Assert.Throws<SqlMcpException>(() => router.Resolve("deploy_tsql_script", Args(new { database = db, dryRun = true })));
        Assert.Equal(ErrorCodes.DeploymentNotAllowed, ex.ErrorCode);
        var readOnly = router.Resolve("health_check", Args(new { database = "Live" })).Target;
        await Assert.ThrowsAsync<SqlMcpException>(() => readOnly.Connections.GetReadWriteConnectionStringAsync(db, default));
        Assert.Equal(0, readOnly.Connections.CredentialReadCount);
        Assert.Equal(0, router.Default.Connections.CredentialReadCount);
        Assert.Same(router.Default, router.Resolve("deploy_tsql_script", Args(new { database = "Test" })).Target);
        Assert.Throws<SqlMcpException>(() => router.Resolve("deploy_tsql_script", null));
    }

    [Fact]
    public async Task CrossServerComparisonBindsIndependentContextsAndValidatesBothSidesBeforeConnecting()
    {
        var router = Router();
        var (left, right) = router.Resolve("compare_modules", Args(new { database = "Test", otherDatabase = "History" }));
        Assert.NotNull(right);
        Assert.NotSame(left.Metadata, right.Metadata);
        using var first = left.Connections.UseDatabase("Test");
        Assert.Equal("Live", right.Connections.CurrentDatabase);
        using var second = right.Connections.UseDatabase("History");
        Assert.Equal("Test", left.Connections.CurrentDatabase);
        Assert.Equal("History", right.Connections.CurrentDatabase);
        var inverse = router.Resolve("compare_modules", Args(new { database = "Live", otherDatabase = "Dev" }));
        Assert.Same(right, inverse.Target);
        Assert.Same(left, inverse.Comparison);
        Assert.Throws<SqlMcpException>(() => router.Resolve("compare_modules", Args(new { otherDatabase = "Missing" })));
        await Assert.ThrowsAsync<SqlMcpException>(() => left.Metadata.CompareModulesAsync("dbo", "p", "dbo", "Dev.dbo.p",
            false, null, null, null, default, "Test", "History", right.Metadata));
        Assert.Equal(0, left.Connections.CredentialReadCount);
        Assert.Equal(0, right.Connections.CredentialReadCount);
    }

    [Fact]
    public async Task CrossServerDiffReadsEachDefinitionFromItsOwnBackend()
    {
        var router = Router();
        var (left, right) = router.Resolve("compare_modules", Args(new { database = "Test", otherDatabase = "History" }));
        Assert.NotNull(right);
        var calls = new List<string>();
        var result = await left.Metadata.CompareModulesCoreAsync("dbo", "p", "dbo", "p", true, null, null, null,
            default, "Test", "History", right.Metadata, async (source, schema, name, ct) =>
            {
                await Task.Yield();
                var backend = source == left.Metadata ? left : right;
                calls.Add(backend.Connections.CurrentDatabase);
                var value = backend == left ? 1 : 2;
                return new SqlMetadataService.ModuleDefinitionInfo(schema, name, "procedure", "SQL_STORED_PROCEDURE",
                    DateTime.UnixEpoch, DateTime.UnixEpoch, true, false, $"CREATE PROCEDURE dbo.p AS SELECT {value};");
            });
        Assert.Equal(new[] { "Test", "History" }, calls);
        var json = JsonSerializer.SerializeToElement(result, JsonResponse.Options);
        Assert.Equal("dev.invalid", json.GetProperty("left").GetProperty("server").GetString());
        Assert.Equal("live.invalid", json.GetProperty("right").GetProperty("server").GetString());
        Assert.False(json.GetProperty("comparison").GetProperty("exactMatch").GetBoolean());
        Assert.Equal("Dev", left.Connections.CurrentDatabase);
        Assert.Equal("Live", right.Connections.CurrentDatabase);
    }

    [Fact]
    public async Task ParallelCallsAndReloadKeepCredentialsAndPoolsSeparate()
    {
        var router = Router();
        var live = router.Resolve("test_connection", Args(new { database = "Live" })).Target;
        await Task.WhenAll(Enumerable.Range(0, 64).Select(async i =>
        {
            var dev = i % 2 == 0;
            var database = dev ? "Test" : "History";
            var (backend, _) = router.Resolve("test_connection", Args(new { database }));
            using var scope = backend.Connections.UseDatabase(database);
            await Task.Yield();
            var connection = new SqlConnectionStringBuilder(await backend.Connections.GetConnectionStringAsync(default));
            Assert.Equal(database, connection.InitialCatalog);
            Assert.Equal(dev ? "dev-account" : "reader", connection.UserID);
            Assert.Equal(dev ? "dev.invalid" : "live.invalid", connection.DataSource);
        }));
        Assert.Equal(1, live.Connections.CredentialReadCount);
        Assert.Equal(1, router.Default.Connections.CredentialReadCount);
        router.Default.Connections.Reload();
        Assert.Null(router.Default.Connections.CachedUserName);
        Assert.Equal("reader", live.Connections.CachedUserName);
    }

    [Fact]
    public async Task ScopedServiceUsesSelectedGuardAndReportsPolicySeparatelyFromDriverIntent()
    {
        var router = Router();
        using var logger = new LoggerConfiguration().CreateLogger();
        var route = new SqlRequestRoute();
        Assert.Throws<InvalidOperationException>(() => route.Service);
        var backend = router.Resolve("reload_connection", Args(new { database = "History" })).Target;
        route.Bind(backend, null, logger);
        Assert.Throws<InvalidOperationException>(() => route.Bind(router.Default, null, logger));
        var result = await route.Service.ReloadConnectionAsync(default, "History");
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        using var json = JsonDocument.Parse(text);
        var context = json.RootElement.GetProperty("connectionContext");
        Assert.Equal("History", context.GetProperty("database").GetString());
        Assert.Equal("live.invalid", context.GetProperty("server").GetString());
        Assert.True(context.GetProperty("readOnly").GetBoolean());
        Assert.Equal("ReadWrite", context.GetProperty("applicationIntent").GetString());
    }
}
