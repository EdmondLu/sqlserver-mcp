using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Features.Writes;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class GuardedDataExecutionTests
{
    private static readonly DatabasePolicy Policy = new("sample", new PermissionProfile
    {
        Permissions = ["INSERT", "SELECT", "UPDATE", "DELETE", "EXECUTE"],
        ProcedureSchemas = ["demo"],
        MaxAffectedRows = 3
    }, []);

    private const string Batch = """
        INSERT demo.Items(Id) VALUES (1), (2);
        UPDATE demo.Items SET Flag = 1 WHERE Id = 2;
        DELETE FROM demo.Items WHERE Id = 3;
        """;

    [Fact]
    public void RecursiveSeedDataRequiresSelectAndInsertWithoutAnInsertFilter()
    {
        const string sql = """
            WITH numbers(n) AS (
                SELECT 1 UNION ALL SELECT n + 1 FROM numbers WHERE n < 10
            )
            INSERT demo.Items(Id, Label, Stamp)
            SELECT n, CONCAT(N'item-', n), DATEADD(day, n, SYSUTCDATETIME()) FROM numbers
            OPTION (MAXRECURSION 10);
            """;
        var plan = GuardedDataSql.Authorize(sql, Policy);
        Assert.Equal(SqlPermission.Select | SqlPermission.Insert, plan.Required);
        Assert.Equal("[demo].[Items]", Assert.Single(plan.Statements).Target);
    }

    [Theory]
    [InlineData("TRUNCATE TABLE demo.Items")]
    [InlineData("SELECT * INTO demo.Items FROM demo.Source")]
    [InlineData("USE OtherDatabase; INSERT demo.Items VALUES (1)")]
    [InlineData("INSERT demo.Items VALUES (@__directRows)")]
    [InlineData("INSERT demo.Items VALUES ((SELECT 1 FROM [Elsewhere].[demo].[Items]))")]
    [InlineData("INSERT demo.Items VALUES (1); ROLLBACK;")]
    [InlineData("INSERT #local VALUES (1)")]
    [InlineData("UPDATE demo.Items SET Flag = 1 WHERE Id = [Id]")]
    [InlineData("DELETE demo.Items WHERE Id = 1 OR NOT (Id <> Id)")]
    [InlineData("DELETE demo.Items WHERE Id = 1 OPTION (RECOMPILE)")]
    [InlineData("DELETE demo.Items WHERE EXISTS (SELECT 1 FROM demo.Seed WHERE Flag = 1) OR 1=1")]
    public void RejectsUnsupportedStatementsCountVariableReferencesAndUnfilteredWrites(string sql)
        => Assert.Throws<SqlMcpException>(() => GuardedDataSql.Authorize(sql, Policy));

    [Fact]
    public void CountUsesOneServerSideBigintOutputImmediatelyAfterTheWrite()
    {
        var plan = GuardedDataSql.Authorize("INSERT demo.Items(Label) VALUES (N'x;--'); -- trailing", Policy);
        var statement = Assert.Single(plan.Statements);
        using var command = new SqlCommand();
        var count = WriteCommands.ConfigureCountedDml(command, statement.Sql);
        Assert.Equal(SqlDbType.BigInt, Assert.IsType<SqlParameter>(count).SqlDbType);
        Assert.Equal(ParameterDirection.Output, count.Direction);
        Assert.Equal(statement.Sql + "\n;SET " + count.ParameterName + " = ROWCOUNT_BIG();", command.CommandText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AcceptanceAtLimitCommitsOnlyWhenRequested(bool preview)
    {
        var transaction = new RecordingTransaction();
        var changes = await Apply(transaction, preview, new Queue<object?>([2L, 1L, 0L]));
        Assert.Equal([2L, 1L, 0L], changes.Select(c => c.AffectedRows));
        Assert.Equal(["Insert", "Update", "Delete"], changes.Select(c => c.Operation));
        Assert.All(changes, change => Assert.Equal("[demo].[Items]", change.Target));
        Assert.Equal([preview ? "rollback" : "commit"], transaction.Events);
    }

    [Fact]
    public async Task CumulativeLimitAbortsBeforeNextWriteWithoutOverflow()
    {
        foreach (var second in new[] { 2L, long.MaxValue })
        {
            var transaction = new RecordingTransaction();
            var counts = new Queue<object?>([2L, second, 0L]);
            var error = await Assert.ThrowsAsync<SqlMcpException>(() => Apply(transaction, false, counts));
            Assert.Equal(ErrorCodes.SqlGuardRejected, error.ErrorCode);
            Assert.Equal(2, error.LineNumber);
            Assert.Single(counts);
            Assert.Equal(["rollback"], transaction.Events);
        }
    }

    [Fact]
    public async Task MissingNegativeAndWronglyTypedCountsFailClosedEvenOnPreview()
    {
        foreach (var invalid in new object?[] { null, DBNull.Value, -1L, 1, "0" })
        {
            var transaction = new RecordingTransaction();
            var counts = new Queue<object?>([invalid, 1L, 0L]);
            var error = await Assert.ThrowsAsync<SqlMcpException>(() => Apply(transaction, true, counts));
            Assert.Equal(ErrorCodes.SqlGuardRejected, error.ErrorCode);
            Assert.Equal(1, error.LineNumber);
            Assert.Equal(2, counts.Count);
            Assert.Equal(["rollback"], transaction.Events);
        }
    }

    private static async Task<GuardedDataChange[]> Apply(RecordingTransaction transaction, bool preview, Queue<object?> counts)
    {
        var plan = GuardedDataSql.Authorize(Batch, Policy);
        var result = await GuardedDataTransaction.RunAsync(transaction, preview,
            async () => await GuardedDataTransaction.ApplyAsync(plan, Policy.MaxAffectedRows,
                (_, _) => Task.FromResult(counts.Dequeue()), default), default);
        return Assert.IsType<GuardedDataChange[]>(result);
    }

    [Fact]
    public async Task EscapedDualResponseOverBudgetRollsBackBeforeCommit()
    {
        var options = new SqlServerMcpOptions
        {
            Server = "offline.invalid", Database = "Sample", ConnectionName = "sample",
            CredentialTarget = "unused", Policy = Policy, Limits = new LimitOptions { MaxResultMb = 1 },
            Response = new ResponseOptions { Format = "dual" }
        };
        var service = new SqlMetadataService(options, new SqlConnectionFactory(options, new OfflineReader()),
            new ReadonlySqlGuard(options), ToolResponse.GetSuccessPayloadLengthBytes);
        var result = new { value = new string('"', 240_000) };
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(result, JsonResponse.Options).Length < 1024 * 1024);
        var transaction = new RecordingTransaction();
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            GuardedDataTransaction.RunAsync(transaction, false, () =>
            {
                service.EnsureQueryResultBudget(result);
                return Task.FromResult<object>(result);
            }, default));
        Assert.Equal(ErrorCodes.ResultTooLarge, error.ErrorCode);
        Assert.Equal(["rollback"], transaction.Events);
    }

    [Fact]
    public async Task CancellationBeforeCommitRollsBackWithAnUncancelledToken()
    {
        using var source = new CancellationTokenSource();
        var transaction = new RecordingTransaction();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GuardedDataTransaction.RunAsync(transaction, false, () =>
            {
                source.Cancel();
                return Task.FromResult<object>(42);
            }, source.Token));
        Assert.Equal(["rollback"], transaction.Events);
    }

    [Fact]
    public async Task FailedRollbackRetainsOriginalFailureAndWarnsAgainstRetry()
    {
        var transaction = new RecordingTransaction { FailRollback = true };
        var original = new SqlMcpException(ErrorCodes.SqlGuardRejected, "execution failed", "limit exceeded",
            sqlErrorNumber: 207, lineNumber: 2, errorDetails: new { failedBatchIndex = 2 });
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            GuardedDataTransaction.RunAsync(transaction, false, () => throw original, default));

        var details = AssertUnknown(error, "rollback");
        Assert.Same(original, error.InnerException);
        Assert.Contains(original.Message, error.Message);
        Assert.Equal(original.Detail, error.Detail);
        Assert.Equal(original.LineNumber, error.LineNumber);
        Assert.Equal(original.SqlErrorNumber, error.SqlErrorNumber);
        Assert.Equal("rollback failed", details.GetProperty("rollbackError").GetString());
        Assert.Equal(original.ErrorCode, details.GetProperty("originalErrorCode").GetString());
        Assert.Equal(2, details.GetProperty("originalErrorDetails").GetProperty("failedBatchIndex").GetInt32());
        Assert.Equal(["rollback"], transaction.Events);
    }

    [Fact]
    public async Task PreviewRequiresConfirmedRollback()
    {
        var transaction = new RecordingTransaction { FailRollback = true };
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            GuardedDataTransaction.RunAsync(transaction, true, () => Task.FromResult<object>(42), default));
        AssertUnknown(error, "rollback");
        Assert.Equal("rollback failed", error.InnerException?.Message);
        Assert.Equal(["rollback"], transaction.Events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommitFailureIsAmbiguousEvenIfCleanupSucceeds(bool failRollback)
    {
        var transaction = new RecordingTransaction { FailCommit = true, FailRollback = failRollback };
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            GuardedDataTransaction.RunAsync(transaction, false, () => Task.FromResult<object>(42), default));
        AssertUnknown(error, "commit");
        Assert.Equal("commit failed", error.InnerException?.Message);
        Assert.Equal(["commit", "rollback"], transaction.Events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DetachedTransactionCannotConfirmRollback(bool preview)
    {
        var transaction = new RecordingTransaction { Detached = true };
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            GuardedDataTransaction.RunAsync(transaction, preview, () => Task.FromResult<object>(42), default));
        AssertUnknown(error, "transaction_state");
        Assert.Empty(transaction.Events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcedureFailureAfterOriginalTransactionDetachesIsNotAConfirmedRollback(bool preview)
    {
        var transaction = new RecordingTransaction();
        var failure = new SqlMcpException(ErrorCodes.ResultTooLarge, "Procedure results exceeded the limit.");
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            GuardedDataTransaction.RunAsync(transaction, preview, () =>
            {
                // The command ended the original transaction before result processing failed.
                transaction.Detached = true;
                throw failure;
            }, default));

        var details = AssertUnknown(error, "rollback");
        Assert.Same(failure, error.InnerException);
        Assert.Equal(ErrorCodes.ResultTooLarge, details.GetProperty("originalErrorCode").GetString());
        Assert.Empty(transaction.Events);
    }

    [Fact]
    public async Task CancellationWithFailedRollbackDoesNotBecomeAnOrdinaryTimeout()
    {
        var transaction = new RecordingTransaction { FailRollback = true };
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            GuardedDataTransaction.RunAsync(transaction, false, () => throw new OperationCanceledException(), default));

        var details = AssertUnknown(error, "rollback");
        Assert.IsType<OperationCanceledException>(error.InnerException);
        Assert.Equal(ErrorCodes.SqlTimeout, details.GetProperty("originalErrorCode").GetString());
        Assert.Equal(["rollback"], transaction.Events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CleanupCannotConfirmOutcomeOfReplacedTransaction(bool failRollback)
    {
        var transaction = new RecordingTransaction { FailRollback = failRollback };
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            GuardedDataTransaction.RunAsync(transaction, false,
                () => throw TransactionOutcome.Changed(ErrorCodes.SqlGuardRejected), default));
        var details = AssertUnknown(error, "transaction_state");
        Assert.Equal(ErrorCodes.SqlGuardRejected, details.GetProperty("originalErrorCode").GetString());
        Assert.Equal(["rollback"], transaction.Events);
    }

    [Fact]
    public async Task UnconfirmedDeploymentCommitSkipsInspection()
    {
        var transaction = new RecordingTransaction { FailCommit = true };
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            DeploymentService.CommitAndInspectDeploymentAsync(transaction, "SampleDb", "sample-hash", [], () =>
            {
                transaction.Events.Add("inspect");
                return Task.FromResult<object>(42);
            }));

        AssertUnknown(error, "commit");
        Assert.Equal(["commit", "rollback"], transaction.Events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedDeploymentInspectionReportsCommitWithoutRetry(bool cancelled)
    {
        var transaction = new RecordingTransaction();
        Exception failure = cancelled ? new OperationCanceledException() : new InvalidOperationException("snapshot failed");
        var result = await DeploymentService.CommitAndInspectDeploymentAsync(
            transaction, "SampleDb", "sample-hash", ["sample.before.sql"], () =>
            {
                transaction.Events.Add("inspect");
                return Task.FromException<object>(failure);
            });
        Assert.Equal(["commit", "inspect"], transaction.Events);
        var options = new SqlServerMcpOptions
        {
            Server = "offline.invalid", Database = "SampleDb", CredentialTarget = "unused",
            Response = new ResponseOptions { Format = ResponseOptions.StructuredOnly }
        };
        var reply = ToolResponse.SuccessResult("deploy_tsql_script", result, options, null, 1, readOnlyOverride: false);
        Assert.False(reply.IsError);
        Assert.NotNull(reply.StructuredContent);
        var response = reply.StructuredContent.Value;

        Assert.True(response.GetProperty("ok").GetBoolean());
        Assert.True(response.GetProperty("transactionCommitted").GetBoolean());
        Assert.False(response.GetProperty("retryable").GetBoolean());
        Assert.Contains("Do not retry", response.GetProperty("warning").GetString());
        Assert.Equal("SampleDb", response.GetProperty("database").GetString());
        Assert.Equal("sample-hash", response.GetProperty("source").GetProperty("scriptSha256").GetString());
        Assert.Equal("sample.before.sql", response.GetProperty("backupFiles")[0].GetString());
        Assert.Equal(failure.Message, response.GetProperty("errorDetails").GetProperty("message").GetString());
    }

    private static JsonElement AssertUnknown(SqlMcpException error, string stage)
    {
        Assert.Equal("TRANSACTION_OUTCOME_UNKNOWN", error.ErrorCode);
        Assert.Contains("Do not retry", error.Hint);
        Assert.NotEmpty(error.Suggestions);
        var details = JsonSerializer.SerializeToElement(error.ErrorDetails, JsonResponse.Options);
        Assert.Equal("unknown", details.GetProperty("transactionOutcome").GetString());
        Assert.Equal(stage, details.GetProperty("stage").GetString());
        Assert.False(details.GetProperty("rollbackConfirmed").GetBoolean());
        Assert.False(details.GetProperty("retryable").GetBoolean());
        return details;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AuthorizedRequestsReachTheConnectionFactoryForExecutionAndPreview(bool rollback)
    {
        var policy = new DatabasePolicy("limited", new PermissionProfile
        {
            Permissions = ["INSERT", "EXECUTE"], AllowedProcedures = ["demo.Seed"]
        }, []);
        var service = Service(policy);
        // Stop at the first dependency after the factory has independently checked the permission mask.
        await Assert.ThrowsAsync<OfflineStop>(() => service.GuardedData.ExecuteDmlAsync(
            "INSERT demo.Items VALUES (1)", rollback, default));
        await Assert.ThrowsAsync<OfflineStop>(() => service.GuardedData.ExecuteProcedureAsync(
            "demo.Seed", null, rollback, default));
    }

    [Fact]
    public async Task TooManyResultSetsPreventsCommit()
    {
        using var table = new DataTable();
        table.Columns.Add("n", typeof(int));
        using var reader = new DataTableReader(Enumerable.Repeat(table, 65).ToArray());
        var transaction = new RecordingTransaction();
        var error = await Assert.ThrowsAsync<SqlMcpException>(() =>
            GuardedDataTransaction.RunAsync(transaction, false,
                async () => await Service(Policy).ReadProcedureResultsAsync(reader, default), default));
        Assert.Equal(ErrorCodes.ResultTooLarge, error.ErrorCode);
        Assert.Equal(["rollback"], transaction.Events);
    }

    [Fact]
    public async Task ProcedureResultSetsShareTheRowBudgetAndExposeTruncation()
    {
        using var table = new DataTable();
        table.Columns.Add("n", typeof(int));
        table.Rows.Add(1);
        table.Rows.Add(2);
        using var reader = new DataTableReader([table, table, table]);
        var sets = JsonSerializer.SerializeToElement(await Service(Policy).ReadProcedureResultsAsync(reader, default));
        Assert.Equal(3, sets.GetArrayLength());
        Assert.Equal(2, sets[0].GetProperty("rowCount").GetInt32());
        Assert.False(sets[0].GetProperty("truncated").GetBoolean());
        Assert.Equal(1, sets[1].GetProperty("rowCount").GetInt32());
        Assert.True(sets[1].GetProperty("truncated").GetBoolean());
        Assert.Equal(0, sets[2].GetProperty("rowCount").GetInt32());
        Assert.True(sets[2].GetProperty("truncated").GetBoolean());
    }

    private static SqlMetadataService Service(DatabasePolicy policy)
    {
        var options = new SqlServerMcpOptions
        {
            Server = "offline.invalid", Database = "Sample", ConnectionName = "sample",
            CredentialTarget = "unused", Policy = policy, Limits = new LimitOptions { MaxRows = 3 }
        };
        return new SqlMetadataService(options, new SqlConnectionFactory(options, new OfflineReader()),
            new ReadonlySqlGuard(options), ToolResponse.GetSuccessPayloadLengthBytes);
    }

    private sealed class OfflineStop : Exception;

    private sealed class OfflineReader : IWindowsCredentialReader
    {
        public WindowsCredential ReadGenericCredential(string target) => throw new OfflineStop();
    }

    private sealed class RecordingTransaction : DbTransaction
    {
        internal readonly List<string> Events = [];
        internal bool FailRollback { get; init; }
        internal bool FailCommit { get; init; }
        internal bool Detached { get; set; }
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        private readonly SqlConnection _connection = new();
        protected override DbConnection? DbConnection => Detached ? null : _connection;

        public override void Commit()
        {
            Events.Add("commit");
            if (FailCommit) throw new InvalidOperationException("commit failed");
        }

        public override void Rollback()
        {
            Events.Add("rollback");
            if (FailRollback) throw new InvalidOperationException("rollback failed");
        }
    }
}
