using SqlServerMcp.DataAccess;
using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class SessionContextTests
{
    [Fact]
    public void Validation_NormalizesJsonScalarsAndAcceptsLimits()
    {
        var values = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            """{"curr.company.pt_id":1,"user":"张三","flag":true,"amount":1.5,"clear":null,"big":4294967296}""")!;
        var longest = new string('k', 128);
        values[longest] = new string('x', 4000);
        while (values.Count < 20)
        {
            values.Add($"key{values.Count}", false);
        }

        var context = SqlParameters.ValidateSessionContext(values)!;
        Assert.Equal(20, context.Count);
        Assert.Equal(1, context["curr.company.pt_id"]);
        Assert.Equal("张三", context["user"]);
        Assert.Equal(true, context["flag"]);
        Assert.Equal(1.5m, context["amount"]);
        Assert.Null(context["clear"]);
        Assert.Equal(4294967296L, context["big"]);
        Assert.Equal(values[longest], context[longest]);
        values.Add("extra", null);
        Reject(values);
    }

    [Fact]
    public void Validation_RejectsBadKeysOversizedStringsAndNonScalars()
    {
        foreach (var key in new[] { "", " \t", new string('k', 129) })
        {
            Reject(new() { [key] = 1 });
        }

        object[] invalid = [default(JsonElement), new string('x', 4001), new[] { 1 }, new { nested = true }, DateTime.UtcNow,
            double.NaN, float.PositiveInfinity, JsonSerializer.Deserialize<JsonElement>("[]"),
            JsonSerializer.Deserialize<JsonElement>("{}"), JsonSerializer.Deserialize<JsonElement>("1e500")];
        foreach (var value in invalid)
        {
            Reject(new() { ["key"] = value });
        }
    }

    private static void Reject(Dictionary<string, object?> values)
    {
        var ex = Assert.Throws<SqlMcpException>(() => SqlParameters.ValidateSessionContext(values));
        Assert.Equal(ErrorCodes.ConfigInvalid, ex.ErrorCode);
    }

    [Fact]
    public async Task Showplan_UsesBoundValuesAndClearsAfterRollbackBeforeReuse()
    {
        using var connection = new SqlConnection();
        var pool = new Dictionary<string, object>();
        using var cancellation = new CancellationTokenSource();
        const string key = "id'; EXEC dbo.Run; --";
        const string value = "N'unsafe'; --";
        var session = new FakeSession(connection, pool);
        await using (session)
        {
            await session.StartAsync(new Dictionary<string, object?> { [key] = value, ["id"] = 42 },
                cancellation.Token, showplan: true);
            Assert.Equal(value, pool[key]);
            Assert.Equal(42, pool["id"]);
            cancellation.Cancel();
        }

        Assert.Equal(["begin", $"set {key}", "set id", "SET SHOWPLAN_XML ON;", "SET SHOWPLAN_XML OFF;",
            "rollback", $"clear {key}", "clear id"], session.Events);
        await using var next = new FakeSession(connection, pool);
        await next.StartAsync(null, default);
        Assert.Empty(pool);
        Assert.Empty(next.Events);
    }

    [Fact]
    public async Task PartialSetup_ClearsEvenTheKeyWhoseWriteWasCancelled()
    {
        using var connection = new SqlConnection();
        var pool = new Dictionary<string, object>();
        var session = new FakeSession(connection, pool) { FailAt = "set b" };
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await using (session)
            {
                await session.StartAsync(new Dictionary<string, object?> { ["a"] = 1, ["b"] = 2, ["c"] = 3 },
                    default, showplan: true);
            }
        });
        Assert.Equal(["begin", "set a", "set b", "rollback", "clear a", "clear b"], session.Events);
        Assert.Empty(pool);
    }

    [Theory]
    [InlineData("clear id")]
    [InlineData("rollback")]
    [InlineData("SET SHOWPLAN_XML OFF;")]
    public async Task CleanupFailure_DiscardsPool(string failAt)
    {
        using var connection = new SqlConnection();
        var session = new FakeSession(connection, new()) { FailAt = failAt };
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await using (session)
            {
                await session.StartAsync(new Dictionary<string, object?> { ["id"] = 1 }, default, showplan: true);
            }
        });
        Assert.Contains("rollback", session.Events);
        Assert.Equal("discard", session.Events.Last());
    }

    [Fact]
    public async Task Batch_RollsBackEvenWithoutContext()
    {
        using var connection = new SqlConnection();
        var session = new FakeSession(connection, new());
        await using (session)
        {
            await session.StartAsync(null, default, batch: true);
        }

        Assert.Equal(["begin", "rollback"], session.Events);
    }

    private sealed class FakeSession(SqlConnection connection, Dictionary<string, object> pool)
        : ReadonlySession(connection, 15)
    {
        internal List<string> Events { get; } = [];
        internal string? FailAt { get; init; }

        protected override Task BeginAsync(CancellationToken token) => Record("begin");
        protected override Task RollbackAsync() => Record("rollback");
        protected override void DiscardPool() => Events.Add("discard");

        protected override Task ExecuteAsync(SqlCommand command, CancellationToken token)
        {
            using (command)
            {
                if (command.Parameters.Count == 0)
                {
                    return Record(command.CommandText);
                }

                Assert.Equal("EXEC sys.sp_set_session_context @key = @k, @value = @v, @read_only = 0;", command.CommandText);
                Assert.Equal(2, command.Parameters.Count);
                Assert.Equal(SqlDbType.NVarChar, command.Parameters["@k"].SqlDbType);
                var key = (string)command.Parameters["@k"].Value;
                var value = command.Parameters["@v"].Value;
                if (value == DBNull.Value)
                {
                    Assert.False(token.CanBeCanceled);
                    pool.Remove(key);
                    return Record($"clear {key}");
                }

                pool[key] = value;
                return Record($"set {key}");
            }
        }

        private Task Record(string action)
        {
            Events.Add(action);
            if (action == FailAt)
            {
                throw new OperationCanceledException();
            }

            return Task.CompletedTask;
        }
    }
}
