using SqlServerMcp.DataAccess;
using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Features;
using SqlServerMcp.Features.Queries;
using SqlServerMcp.Features.QueryStore;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class QueryServiceTests
{
    private static SqlMetadataService Target(string connection = "dev")
    {
        var options = new SqlServerMcpOptions
        {
            Server = "offline.invalid", Database = "SampleDb", ConnectionName = connection,
            CredentialTarget = "unused", Policy = new("readonly", PermissionProfile.Builtins()["readonly"], []),
            Limits = new() { MaxRows = 5, MaxTextLength = 100, MaxResultMb = 1, LockTimeoutMs = 1234, CommandTimeoutSeconds = 23 }
        };
        return new(options, new SqlConnectionFactory(options, new RejectCredentials()),
            new ReadonlySqlGuard(options), ToolResponse.GetSuccessPayloadLengthBytes);
    }

    [Fact]
    public async Task AllBoundReadersHonorCancellationBeforeCredentialAccess()
    {
        var source = Target();
        var token = new CancellationToken(true);
        Func<Task<object>>[] calls =
        [
            () => source.Queries.RunReadonlyQueryAsync("SELECT 1", cancellationToken: token),
            () => source.Queries.RunReadonlyBatchAsync("SELECT 1", cancellationToken: token),
            () => source.Queries.ReadLobAsync("SELECT NULL", null, null, null, false, null, null, null, null, null, null, token),
            () => source.Queries.DescribeQueryResultAsync("SELECT 1", cancellationToken: token),
            () => source.Queries.ExplainQueryPlanAsync("SELECT 1", cancellationToken: token),
            () => source.QueryStore.GetQueryStoreSummaryAsync("dbo", null, null, null, null, null, token),
            () => source.QueryStore.GetQueryStorePlanAsync("dbo", null, "10", false, token)
        ];
        foreach (var call in calls)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(call);
            Assert.Equal(token, error.CancellationToken);
        }
    }

    [Fact]
    public async Task PageResumesOnTheSameTargetWithTemplateContextAndParameters()
    {
        using var table = Row(11);
        table.Rows.Add(22);
        var db = new FixtureReader(table, table);
        var service = new ReadonlyQueryService(Target(), db);
        var parameters = new Dictionary<string, object?> { ["id"] = 7 };
        var context = new Dictionary<string, object?> { ["tenant"] = JsonSerializer.SerializeToElement(3) };
        var template = new Dictionary<string, object?> { [":Page"] = 1 };
        const string sql = "SELECT :Page + @id;";
        Task<object> Page(ReadonlyQueryService queries, string? cursor) =>
            queries.RunReadonlyQueryAsync(sql, parameters, 1, cursor, timeoutSeconds: 41,
                rowFormat: "array", templateValues: template, sessionContext: context);

        var first = Json(await Page(service, null));
        var command = Assert.Single(db.Commands);
        Assert.Equal(QueryReadMode.Query, command.Mode);
        Assert.Equal("SET LOCK_TIMEOUT 1234;\nSELECT 1 + @id;", command.Sql);
        Assert.Equal(41, command.TimeoutSeconds);
        Assert.Equal(3, command.SessionContext!["tenant"]);
        Assert.Equal(SqlDbType.Int, Assert.Single(command.Parameters).DbType);
        Assert.Equal(11, first.GetProperty("rows")[0][0].GetInt32());
        var next = first.GetProperty("nextRequest");
        Assert.Equal("dev", next.GetProperty("connection").GetString());
        Assert.Equal("SampleDb", next.GetProperty("database").GetString());
        Assert.Equal(sql, next.GetProperty("sql").GetString());
        Assert.Equal("compact", next.GetProperty("rowFormat").GetString());
        var cursor = next.GetProperty("cursor").GetString();
        var other = new ReadonlyQueryService(Target("mirror"), db);
        var mismatch = await Assert.ThrowsAsync<SqlMcpException>(() => Page(other, cursor));
        Assert.Equal(ErrorCodes.ConfigInvalid, mismatch.ErrorCode);
        Assert.Single(db.Commands);
        var second = Json(await Page(service, cursor));
        Assert.Equal(22, second.GetProperty("rows")[0][0].GetInt32());
        Assert.False(second.GetProperty("hasMore").GetBoolean());
    }

    [Fact]
    public async Task BatchReturnsAllSetsAfterCleanupWithCumulativeLimitsAndNoCursor()
    {
        using var first = Row(1);
        first.Rows.Add(2);
        using var second = Row(new string('x', 101));
        var db = new FixtureReader(first, second) { MultiResult = true };
        var service = new ReadonlyQueryService(Target(), db);
        const string sql = "SELECT 1 AS id INTO #t; SELECT id FROM #t; SELECT 'value';";
        var result = Json(await service.RunReadonlyBatchAsync(sql, maxRows: 1, rowFormat: "compact"));
        var request = Assert.Single(db.Commands);
        Assert.Equal(QueryReadMode.Batch, request.Mode);
        Assert.Equal("SET NOCOUNT ON; SET LOCK_TIMEOUT 1234;\n" + sql, request.Sql);
        Assert.Equal(23, request.TimeoutSeconds);
        Assert.True(result.GetProperty("transactionRolledBack").GetBoolean());
        Assert.False(result.GetProperty("businessWritesAllowed").GetBoolean());
        Assert.Equal(2, result.GetProperty("totalRowCount").GetInt32());
        Assert.Equal(2, result.GetProperty("resultSets").GetArrayLength());
        Assert.Equal("maxRows,maxTextLength", result.GetProperty("truncation").GetProperty("reason").GetString());
        Assert.False(result.GetProperty("nextRequest").TryGetProperty("cursor", out _));

        var failed = new FixtureReader(first) { CleanupFailure = new InvalidOperationException("rollback failed") };
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ReadonlyQueryService(Target(), failed).RunReadonlyBatchAsync(sql));
        Assert.Same(failed.CleanupFailure, failure);
    }

    [Fact]
    public async Task FilePlanStripsStatementTextFromXmlAndSummaryAfterTemplateExpansion()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sql");
        try
        {
            await File.WriteAllTextAsync(path, "SELECT :Page;");
            using var plans = Row("""<ShowPlanXML><StmtSimple StatementType="SELECT" StatementText="SELECT 731;" /></ShowPlanXML>""");
            var db = new FixtureReader(plans);
            var result = Json(await new ReadonlyQueryService(Target(), db).ExplainQueryPlanAsync(
                sqlFile: path, includeXml: true, timeoutSeconds: 35,
                templateValues: new Dictionary<string, object?> { [":Page"] = 731 },
                sessionContext: new Dictionary<string, object?> { ["id"] = 42 }));
            var command = Assert.Single(db.Commands);
            Assert.Equal(QueryReadMode.Showplan, command.Mode);
            Assert.Equal("SELECT 731;", command.Sql);
            Assert.Equal(35, command.TimeoutSeconds);
            Assert.Equal(42, command.SessionContext!["id"]);
            Assert.Equal(path, result.GetProperty("sourceFile").GetProperty("path").GetString());
            Assert.DoesNotContain("SELECT 731", result.GetRawText());
            Assert.DoesNotContain("StatementText", result.GetProperty("showplanXml")[0].GetString());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task DescribeBindsExpandedSqlAndTypesWithoutEmbeddingParameterValues()
    {
        using var columns = Row(1, "label", true, "nvarchar(20)", 231, (short)40, 0, 0,
            DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
        string[] names = ["column_ordinal", "name", "is_nullable", "system_type_name", "system_type_id",
            "max_length", "precision", "scale", "collation_name", "error_number", "error_severity", "error_state", "error_message"];
        for (var i = 0; i < names.Length; i++) columns.Columns[i].ColumnName = names[i];
        var db = new FixtureReader(columns);
        var result = Json(await new ReadonlyQueryService(Target(), db).DescribeQueryResultAsync(
            "SELECT @id WHERE {0};", new Dictionary<string, object?> { ["id"] = 719 },
            new Dictionary<string, object?> { ["0"] = "1=1" }, sessionContext: new Dictionary<string, object?> { ["tenant"] = 1 }));
        var meta = Assert.Single(db.Statements);
        Assert.Contains("sys.dm_exec_describe_first_result_set(@tsql, @params, 0)", meta.Sql);
        Assert.Equal(new QueryArgument("@tsql", SqlDbType.NVarChar, "SELECT @id WHERE 1=1;", -1), meta.Args[0]);
        Assert.Equal(new QueryArgument("@params", SqlDbType.NVarChar, "@id int", -1), meta.Args[1]);
        Assert.Equal(1, meta.Context!["tenant"]);
        Assert.True(result.GetProperty("template").GetProperty("applied").GetBoolean());
        Assert.True(result.GetProperty("columns")[0].GetProperty("nullable").GetBoolean());
        Assert.Equal(20, result.GetProperty("columns")[0].GetProperty("maxLengthCharacters").GetInt32());
    }

    [Fact]
    public async Task LobEnforcesShapeAndDistinguishesNullFromAnExpiredCursor()
    {
        using var empty = Row(DBNull.Value);
        using var extra = Row(DBNull.Value);
        extra.Rows.Add(DBNull.Value);
        var source = Target();
        var db = new FixtureReader(empty, empty, extra);
        var service = new ReadonlyQueryService(source, db);
        const string sql = "SELECT NULL;";
        Task<object> Read(string? cursor) => service.ReadLobAsync(sql, null, 128, cursor, false,
            null, null, null, null, null, null, default);
        var result = Json(await Read(null));
        Assert.Equal("null", result.GetProperty("kind").GetString());
        var request = Assert.Single(db.Commands);
        Assert.Equal(QueryReadMode.Lob, request.Mode);
        Assert.Equal(23, request.TimeoutSeconds);
        Assert.Equal("SET LOCK_TIMEOUT 1234;\n" + sql, request.Sql);
        var fingerprint = LobValueCodec.ComputeSha256Hex(Encoding.UTF8.GetBytes($"read_lob\n{source.CursorDatabase}\n{sql}\nnull"));
        var cursor = LobValueCodec.EncodeCursor(new(1, fingerprint, "prior", "raw-bytes", "binary", 2, 2));
        var stale = await Assert.ThrowsAsync<SqlMcpException>(() => Read(cursor));
        Assert.Equal(ErrorCodes.LobCursorExpired, stale.ErrorCode);
        var shape = await Assert.ThrowsAsync<SqlMcpException>(() => Read(null));
        Assert.Equal(ErrorCodes.LobShapeInvalid, shape.ErrorCode);
    }

    [Fact]
    public async Task StoreReadsStateBeforeScopedSummaryAndBindsIdenticalWaitWindow()
    {
        using var identity = Row(16, 54);
        using var state = Row("READ_WRITE", "READ_WRITE", 0, 60L);
        using var summary = new DataTable();
        using var waits = Row(1, "CPU", 10L, 5d, 7L);
        var db = new FixtureReader(identity, state, summary, waits);
        var result = Json(await new QueryStoreService(Target(), db).GetQueryStoreSummaryAsync(
            "sales", "Orders", null, null, 50, "cpu", default, executionType: "aborted", includeWaitStats: true));
        Assert.Equal(4, db.Statements.Count);
        Assert.All(db.Statements, call => Assert.StartsWith("SET LOCK_TIMEOUT 1234;\n", call.Sql));
        Assert.Equal(new QueryArgument("@schema", SqlDbType.NVarChar, "sales", 128), db.Statements[0].Args[0]);
        Assert.Equal(new QueryArgument("@name", SqlDbType.NVarChar, "Orders", 128), db.Statements[0].Args[1]);
        Assert.Contains("FROM sys.database_query_store_options;", db.Statements[1].Sql);
        var args = db.Statements[2].Args;
        Assert.Equal(new QueryArgument("@objectId", SqlDbType.Int, 54), args[2]);
        Assert.Equal(new QueryArgument("@executionType", SqlDbType.TinyInt, (byte)3), args[3]);
        Assert.Equal(new QueryArgument("@take", SqlDbType.Int, 6), args[^1]);
        Assert.Equal(args[..4], db.Statements[3].Args[..4]);
        Assert.Equal(new QueryArgument("@waitTake", SqlDbType.Int, 5), db.Statements[3].Args[^1]);
        Assert.Equal("no_data", result.GetProperty("status").GetString());
        Assert.Equal(5, result.GetProperty("limit").GetInt32());
        Assert.Equal("CPU", result.GetProperty("waitStats")[0].GetProperty("waitCategoryDesc").GetString());
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(1048577, true)]
    public async Task StorePlanUsesExactBigintAndHonorsXmlBudget(long bytes, bool overLimit)
    {
        using var identity = Row(16, DBNull.Value);
        using var state = Row("READ_ONLY", "READ_WRITE", 1, 60L);
        using var plan = Row(19L, false, bytes, "<ShowPlanXML />", 0L, DBNull.Value, DBNull.Value);
        var db = new FixtureReader(identity, state, plan);
        var service = new QueryStoreService(Target(), db);
        Task<object> Read() => service.GetQueryStorePlanAsync("dbo", null, "9223372036854775807", false, default);
        if (overLimit)
        {
            var error = await Assert.ThrowsAsync<SqlMcpException>(Read);
            Assert.Equal(ErrorCodes.ResultTooLarge, error.ErrorCode);
        }
        else
        {
            var result = Json(await Read());
            Assert.Equal("9223372036854775807", result.GetProperty("planId").GetString());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("xml").ValueKind);
            Assert.Equal("available", result.GetProperty("status").GetString());
        }
        Assert.Equal(3, db.Statements.Count);
        var args = db.Statements[2].Args;
        Assert.Equal(2, args.Length);
        Assert.Equal(new QueryArgument("@planId", SqlDbType.BigInt, long.MaxValue), args[0]);
        Assert.Equal(new QueryArgument("@maxPlanBytes", SqlDbType.BigInt, 1048576L), args[1]);
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, JsonResponse.Options);

    private static DataTable Row(params object[] values)
    {
        var table = new DataTable();
        foreach (var value in values) table.Columns.Add(null, value is DBNull ? typeof(object) : value.GetType());
        table.Rows.Add(values);
        return table;
    }

    private sealed class RejectCredentials : IWindowsCredentialReader
    {
        public WindowsCredential ReadGenericCredential(string target) => throw new InvalidOperationException("Unexpected credential access.");
    }

    private sealed class FixtureReader(params DataTable[] tables) : IReadonlyQueryReader
    {
        private int _next;
        public bool MultiResult { get; init; }
        public Exception? CleanupFailure { get; init; }
        public List<ReadonlyQueryCommand> Commands { get; } = [];
        public List<(string Sql, QueryArgument[] Args, IReadOnlyDictionary<string, object?>? Context)> Statements { get; } = [];

        public async Task<T> ReadAsync<T>(ReadonlyQueryCommand request, Func<DbDataReader, Task<T>> consume,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Commands.Add(request);
            await using var reader = MultiResult ? new DataTableReader(tables) : tables[_next++].CreateDataReader();
            var result = await consume(reader);
            if (CleanupFailure is not null) throw CleanupFailure;
            return result;
        }

        public async Task<List<T>> ReadRowsAsync<T>(string sql, QueryArgument[] arguments, Func<DbDataReader, T> map,
            CancellationToken cancellationToken, IReadOnlyDictionary<string, object?>? sessionContext)
        {
            Statements.Add((sql, arguments, sessionContext));
            await using var reader = tables[_next++].CreateDataReader();
            var rows = new List<T>();
            while (await reader.ReadAsync(cancellationToken)) rows.Add(map(reader));
            return rows;
        }
    }
}
