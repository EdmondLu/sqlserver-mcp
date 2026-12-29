using System.Collections.Frozen;
using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using ModelContextProtocol;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Features.Diagnostics;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Runtime;

namespace SqlServerMcp.Tests;

public sealed class CompiledTargetTests
{
    [Fact]
    public void CompilationKeepsPolicyIndexesLocalAndDetachesFromEditorState()
    {
        var config = SqlServerRouterTests.Parse(SqlServerRouterTests.Fixture);
        var catalog = ConfigCompiler.Compile(config, "test.json");
        var targets = catalog.Targets;
        var dev = targets.Single(t => t.Id == new TargetId("dev", "Test"));
        var main = targets.Single(t => t.Id == new TargetId("dev", "Main"));
        var mirror = targets.Single(t => t.Id == new TargetId("mirror", "Test"));
        config.Connections["dev"].Driver.ApplicationIntent = "ReadWrite";
        config.Connections["dev"].Databases.Clear();
        config.Profiles["cross"].Permissions[0] = "DELETE";
        config.Limits.CommandTimeoutSeconds = 1;
        config.Limits.MaxLobMb = 1;
        config.Response.Format = "dual";
        config.Logging.LogSql = true;
        config.ToolGroups[0] = "edited";
        config.Connections.Clear();
        Assert.Equal(3, catalog.Connections.Count);
        Assert.Contains("core", catalog.ToolGroups);
        Assert.False(catalog.Logging.LogSql);
        Assert.Equal(ResponseOptions.ContentJson, catalog.Offline.Format);
        Assert.Same(catalog.Offline.Limits, dev.Limits);
        Assert.Same(dev.Limits, mirror.Limits);
        Assert.Equal(ResponseOptions.ContentJson, dev.Format);
        Assert.Equal(50, dev.Limits.MaxLobMb);
        Assert.Equal(60, dev.Limits.CommandTimeoutSeconds);

        Assert.Equal(6, targets.Length);
        Assert.Same(dev.ConnectionPolicies, main.ConnectionPolicies);
        Assert.NotSame(dev.ConnectionPolicies, mirror.ConnectionPolicies);
        Assert.Single(mirror.ConnectionPolicies);
        Assert.False(dev.ConnectionPolicies.ContainsKey("test"));
        Assert.True(dev.Policy.HasAnyDeployment);
        Assert.True(mirror.Policy.ReadOnly);
        Assert.True(main.Policy.AllowCrossDatabase);
        Assert.True(main.Policy.Has(SqlPermission.Select));
        Assert.False(main.Policy.Has(SqlPermission.Delete));
        Assert.Equal("ReadOnly", dev.Endpoint.ApplicationIntent);
        Assert.Equal(60, dev.Endpoint.CommandTimeoutSeconds);
    }

    [Fact]
    public void AnEndpointWithoutItsOwnPolicyCannotBecomeATarget()
    {
        var valid = TestTarget.Create();
        var error = Assert.Throws<SqlMcpException>(() => new CompiledTarget(
            valid.Endpoint, FrozenDictionary<string, DatabasePolicy>.Empty, OfflineResponse.Default,
            valid.ConfigPath, valid.Runtime, valid.BackupDirectory));
        Assert.Equal(ErrorCodes.ConfigInvalid, error.ErrorCode);
    }

    [Fact]
    public void RuntimeKeepsTheOriginalProfileAndConnectionAfterTheEditorChanges()
    {
        var config = SqlServerRouterTests.Parse("""
            {
              "configVersion":1, "toolGroups":["core","lowcode"],
              "profiles":{"custom":{"permissions":["SELECT","VIEW DEFINITION","EXECUTE","VIEW"],
                "allowedSchemas":["demo"], "procedureSchemas":["lib"], "allowedProcedures":["demo.Test"],
                "linkedReadServers":["LocalLink"]}},
              "connections":{"lab":{"server":"lab.invalid", "credentialId":"saved", "tags":["example"],
                "databases":{"Test":{"profile":"custom","extensions":["dep"]}}}}
            }
            """);
        var registry = new ConnectionRegistry(config, "test.json", new SqlServerRouterTests.Credentials(), ToolResponse.GetSuccessPayloadLengthBytes);
        var definition = config.Connections["lab"];
        var profile = config.Profiles["custom"];
        definition.Tags[0] = "edited";
        definition.Databases["Test"].Extensions[0] = "dyncui";
        profile.AllowedSchemas[0] = "other";
        profile.ProcedureSchemas[0] = "other";
        profile.AllowedProcedures[0] = "other.New";
        profile.LinkedReadServers[0] = "OtherLink";
        config.ToolGroups[1] = "fastreport";
        config.Connections.Clear();

        var target = registry.Lookup("lab", "Test");
        Assert.Same(Assert.Single(registry.Config.Targets), target.Options);
        Assert.Equal("example", Assert.Single(registry.Config.Connections["lab"].Tags));
        Assert.Equal("dep", Assert.Single(target.Options.Policy.Extensions));
        Assert.NotEmpty(target.TextSearch.Targets);
        Assert.All(target.TextSearch.Targets, item => Assert.Equal("dep", item.Profile));
        Assert.Equal("demo", Assert.Single(target.Options.Policy.AllowedSchemas));
        Assert.True(target.Options.Policy.AllowsProcedure("demo", "Test"));
        Assert.True(target.Options.Policy.AllowsProcedure("lib", "P"));
        Assert.False(target.Options.Policy.AllowsProcedure("other", "New"));
        Assert.Equal("LocalLink", Assert.Single(target.Options.Policy.LinkedReadServers));
        Assert.Equal(["lab"], registry.RefreshCredential("lab"));
        Assert.False(target.HasMetadata);
    }

    [Fact]
    public void OfflineOnlyCatalogHasNoSqlResources()
    {
        var reader = new SqlServerRouterTests.Credentials();
        var config = SqlServerRouterTests.Parse("""
            {"configVersion":1, "toolGroups":["core","fastreport"], "response":{"format":"dual"},
             "limits":{"maxLobMb":8},"connections":{}}
            """);
        var registry = new ConnectionRegistry(config, "test.json", reader, ToolResponse.GetSuccessPayloadLengthBytes);
        Assert.Empty(registry.Backends);
        Assert.Null(registry.Authorize("inspect_report_payload", null).Target);
        Assert.Same(registry.Offline, registry.ResponseOptionsFor(null));
        Assert.Equal(ResponseOptions.Dual, registry.Offline.Format);
        Assert.Equal(8, registry.Offline.Limits.MaxLobMb);
        Assert.Equal(0, reader.Reads);
    }

    [Fact]
    public async Task RuntimeAndMetadataShareOneExecutorAndBothPools()
    {
        var reader = new SqlServerRouterTests.Credentials();
        var registry = SqlServerRouterTests.Router(reader);
        var backend = registry.Lookup("dev", "Test");
        var executor = backend.Executor;
        Assert.Same(backend.Options.Policy, backend.Options.ConnectionPolicies["Test"]);
        Assert.Equal(new TargetId("dev", "Test"), executor.Endpoint.Id);
        Assert.False(backend.HasMetadata);
        await Assert.ThrowsAsync<SqlMcpException>(() => executor.DeploymentConnectionStringAsync("History", default));
        Assert.Equal(0, reader.Reads);
        var read = await executor.ReadConnectionStringAsync(default);
        var write = await executor.DeploymentConnectionStringAsync("Test", default);
        Assert.False(backend.HasMetadata);
        Assert.Same(executor, backend.Metadata.Executor);
        Assert.Same(executor.Target, backend.Metadata.Options);
        Assert.Same(read, await backend.Metadata.Executor.ReadConnectionStringAsync(default));
        Assert.Same(write, await backend.Metadata.Executor.DeploymentConnectionStringAsync("Test", default));
        Assert.Equal(ApplicationIntent.ReadOnly, new SqlConnectionStringBuilder(read).ApplicationIntent);
        Assert.Equal(ApplicationIntent.ReadWrite, new SqlConnectionStringBuilder(write).ApplicationIntent);
        Assert.Equal(1, reader.Reads);
        registry.RefreshCredential("mirror");
        Assert.Null(executor.CachedUserName);
        Assert.NotSame(read, await executor.ReadConnectionStringAsync(default));
        Assert.NotSame(write, await executor.DeploymentConnectionStringAsync("Test", default));
        Assert.Equal(2, reader.Reads);
    }

    [Theory]
    [InlineData("content_json")]
    [InlineData("structured_only")]
    [InlineData("dual")]
    public void BudgetMeasuresTheExactResponseAndReservesSpaceBeforeCommit(string format)
    {
        var options = TestTarget.Create("Test", "dev", format: format);
        var result = ToolResponse.SuccessResult("test_connection",
            new { value = "中文\n\"sample\"", id = 9007199254740993L }, options, "example", 9);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(result, McpJsonUtilities.DefaultOptions).LongLength,
            ToolResponse.Measure(result));
        var limit = new ResponseBudget(1);
        limit.EnsureFits(limit.MaxBytes - 256, 256);
        Assert.Equal(ErrorCodes.ResultTooLarge, Assert.Throws<SqlMcpException>(
            () => limit.EnsureFits(limit.MaxBytes - 255, 256)).ErrorCode);
        Assert.Throws<SqlMcpException>(() => limit.EnsureFits(long.MaxValue, 256));
    }

    [Theory]
    [InlineData(-2, ErrorCodes.SqlTimeout)]
    [InlineData(1222, ErrorCodes.SqlLockTimeout)]
    [InlineData(229, ErrorCodes.SqlServerPermissionRequired)]
    public void ProbeSeparatesCommandErrorsFromOpeningTheConnection(int number, string code)
    {
        var error = TargetSqlExecutor.CommandFailure(number, 7, new Exception("test"));
        Assert.Equal(code, error.ErrorCode);
        Assert.Equal(number, error.SqlErrorNumber);
        Assert.Equal(7, error.LineNumber);
        Assert.Null(error.ErrorDetails);
        Assert.Equal(ErrorCodes.SqlConnectionFailed, SqlConnectionFailure.Create([number]).ErrorCode);
    }

    internal sealed class ProbeRows(bool empty = false) : ISingleRowQuery
    {
        public async Task<T?> ReadFirstAsync<T>(string sql, Func<DbDataReader, T> map, CancellationToken token)
            where T : class
        {
            Assert.Equal("SELECT database_name=DB_NAME(), login_name=SUSER_SNAME(), user_name=USER_NAME(), server_name=@@SERVERNAME;",
                string.Join(' ', sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
            using var table = new DataTable();
            foreach (var column in new[] { "database_name", "login_name", "user_name", "server_name" })
                table.Columns.Add(column, typeof(string));
            if (!empty) table.Rows.Add("Test", "login", "local", "node");
            using var reader = table.CreateDataReader();
            return await reader.ReadAsync(token) ? map(reader) : null;
        }
    }

    [Fact]
    public async Task EmptyProbeIsAnError()
    {
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            ConnectionProbeService.ProbeAsync(new ProbeRows(empty: true), default));
        Assert.Equal(ErrorCodes.SqlConnectionFailed, error.ErrorCode);
        Assert.Equal("Connection test returned no rows.", error.Message);
    }
}
