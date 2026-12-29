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

namespace SqlServerMcp.Tests;

public sealed class CompiledTargetTests
{
    [Fact]
    public void CompilationKeepsPolicyIndexesLocalAndDetachesFromEditorState()
    {
        var config = SqlServerRouterTests.Parse(SqlServerRouterTests.Fixture);
        var targets = ConfigCompiler.Compile(config);
        var dev = targets.Single(t => t.Id == new TargetId("dev", "Test"));
        var main = targets.Single(t => t.Id == new TargetId("dev", "Main"));
        var mirror = targets.Single(t => t.Id == new TargetId("mirror", "Test"));
        config.Connections["dev"].Driver.ApplicationIntent = "ReadWrite";
        config.Connections["dev"].Databases.Clear();
        config.Profiles["cross"].Permissions[0] = "DELETE";
        config.Limits.CommandTimeoutSeconds = 1;

        Assert.Equal(6, targets.Length);
        Assert.Same(dev.ConnectionPolicies, main.ConnectionPolicies);
        Assert.NotSame(dev.ConnectionPolicies, mirror.ConnectionPolicies);
        Assert.Single(mirror.ConnectionPolicies);
        Assert.False(dev.ConnectionPolicies.ContainsKey("test"));
        Assert.True(dev.Policy.HasAnyDeployment);
        Assert.True(mirror.Policy.ReadOnly);
        Assert.True(main.AllowCrossDatabase);
        Assert.True(main.Policy.Has(SqlPermission.Select));
        Assert.False(main.Policy.Has(SqlPermission.Delete));
        Assert.Equal("ReadOnly", dev.Endpoint.ApplicationIntent);
        Assert.Equal(60, dev.Endpoint.CommandTimeoutSeconds);
    }

    [Fact]
    public async Task RuntimeAndLegacyAdapterShareTheSameReadAndWriteState()
    {
        var reader = new SqlServerRouterTests.Credentials();
        var registry = SqlServerRouterTests.Router(reader);
        var backend = registry.Lookup("dev", "Test");
        var adapter = backend.Connections;
        var executor = adapter.Executor;
        Assert.Same(backend.Options.Policy, backend.Options.Security.CrossDatabasePolicies!["Test"]);
        Assert.Equal(new TargetId("dev", "Test"), executor.Endpoint.Id);
        Assert.False(backend.HasMetadata);
        await Assert.ThrowsAsync<SqlMcpException>(() => adapter.GetConnectionStringAsync("History", default));
        Assert.Equal(0, reader.Reads);
        var read = await executor.ConnectionStringAsync(false, default);
        Assert.Same(read, await adapter.GetConnectionStringAsync("Test", default));
        var write = await adapter.GetReadWriteConnectionStringAsync("Test", default);
        Assert.Same(write, await executor.ConnectionStringAsync(true, default));
        Assert.Equal(ApplicationIntent.ReadOnly, new SqlConnectionStringBuilder(read).ApplicationIntent);
        Assert.Equal(ApplicationIntent.ReadWrite, new SqlConnectionStringBuilder(write).ApplicationIntent);
        Assert.Equal(1, reader.Reads);
        registry.RefreshCredential("mirror");
        Assert.Null(executor.CachedUserName);
        Assert.False(backend.HasMetadata);
        await adapter.GetConnectionStringAsync(default);
        Assert.Equal(2, reader.Reads);
    }

    [Theory]
    [InlineData("content_json")]
    [InlineData("structured_only")]
    [InlineData("dual")]
    public void BudgetMeasuresTheExactResponseAndReservesSpaceBeforeCommit(string format)
    {
        var options = SqlServerRouterTests.Router().Lookup("dev", "Test").Options;
        options.Response.Format = format;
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
