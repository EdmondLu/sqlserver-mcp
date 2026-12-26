using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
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
        var count = SqlMetadataService.ConfigureCountedDml(command, statement);
        Assert.Equal(SqlDbType.BigInt, count.SqlDbType);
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
    public async Task FailurePreservesOriginalErrorAndPreviewRequiresConfirmedRollback()
    {
        var failed = new RecordingTransaction { FailRollback = true };
        var original = new InvalidOperationException("execution failed");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GuardedDataTransaction.RunAsync(failed, false, () => throw original, default));
        Assert.Same(original, error);
        Assert.Equal(["rollback"], failed.Events);

        var preview = new RecordingTransaction { FailRollback = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GuardedDataTransaction.RunAsync(preview, true, () => Task.FromResult<object>(42), default));
        Assert.Equal(["rollback"], preview.Events);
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
        await Assert.ThrowsAsync<OfflineStop>(() => service.ExecuteDmlAsync(
            "INSERT demo.Items VALUES (1)", rollback, default));
        await Assert.ThrowsAsync<OfflineStop>(() => service.ExecuteProcedureAsync(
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
            new ReadonlySqlGuard(options));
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
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection? DbConnection => null;
        public override void Commit() => Events.Add("commit");

        public override void Rollback()
        {
            Events.Add("rollback");
            if (FailRollback) throw new InvalidOperationException("rollback failed");
        }
    }
}
