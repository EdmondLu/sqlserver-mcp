using System.Text.Json;
using ModelContextProtocol.Protocol;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using SqlServerMcp.Tools;

namespace SqlServerMcp.Tests;

public sealed class SqlGroupingAndCollationErrorTests
{
    [Theory]
    [InlineData(8120, "SQL_UNGROUPED_SELECT_COLUMN", "SELECT", "MAX(")]
    [InlineData(8127, "SQL_UNGROUPED_ORDER_BY_COLUMN", "ORDER BY", "ORDER BY total")]
    public async Task UngroupedColumnsExplainHowToKeepTheIntendedGroups(
        int number, string code, string clause, string example)
    {
        var error = await ReportAsync(number);
        Assert.Equal(code, error.GetProperty("errorCode").GetString());
        var hint = error.GetProperty("hint").GetString();
        Assert.Contains(clause, hint);
        Assert.Contains("GROUP BY", hint);
        Assert.Contains("split groups", hint);
        Assert.Contains(example, error.GetProperty("suggestions")[0].GetString());
    }

    [Theory]
    [InlineData(451, "UNION ALL", "each branch")]
    [InlineData(468, "joins", "COLLATE DATABASE_DEFAULT")]
    [InlineData(4191, "STRING_AGG", "COLLATE DATABASE_DEFAULT")]
    public async Task CollationConflictsCoverCorrespondingUnionColumnsAndExistingCases(
        int number, string operation, string action)
    {
        var error = await ReportAsync(number);
        Assert.Equal(ErrorCodes.SqlCollationConflict, error.GetProperty("errorCode").GetString());
        Assert.Contains(operation, error.GetProperty("hint").GetString());
        Assert.Contains(error.GetProperty("suggestions").EnumerateArray(), item => item.GetString()!.Contains(action));
    }

    [Fact]
    public async Task UnconfirmedRollbackTakesPrecedenceOverGroupingAdvice()
    {
        var error = await ReportAsync(8120, rollbackFailed: true);
        Assert.Equal(ErrorCodes.TransactionOutcomeUnknown, error.GetProperty("errorCode").GetString());
        Assert.Contains("Do not retry", error.GetProperty("hint").GetString());
        Assert.Contains("Do not retry", error.GetProperty("suggestions")[0].GetString());
        var details = error.GetProperty("errorDetails");
        Assert.False(details.GetProperty("retryable").GetBoolean());
        Assert.Equal("SQL_UNGROUPED_SELECT_COLUMN", details.GetProperty("originalErrorCode").GetString());
    }

    private static async Task<JsonElement> ReportAsync(int number, bool rollbackFailed = false)
    {
        using var logger = new LoggerConfiguration().CreateLogger();
        var backend = new SqlBackend(new SqlServerMcpOptions
        {
            Server = "offline.invalid", Database = "Sample", CredentialTarget = "unused"
        }, new OfflineReader());
        var service = new SqlServerToolService(backend.Options, backend.Connections, backend.Metadata, logger);
        var failure = new SqlMcpException(SqlServerToolService.ClassifySqlError(number),
            "Failure Pwd=synthetic-value", "Password=synthetic-value", sqlErrorNumber: number, lineNumber: 7);
        if (rollbackFailed)
            failure = TransactionOutcome.Unknown("rollback", failure, new InvalidOperationException("Pwd=synthetic-value"));

        var reply = await service.RunBound(rollbackFailed ? "execute_dml" : "run_readonly_query",
            _ => throw failure, write: rollbackFailed);
        Assert.True(reply.IsError);
        Assert.Equal(0, backend.Connections.CredentialReadCount);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(reply.Content)).Text!;
        Assert.DoesNotContain("synthetic-value", text);
        Assert.Contains("<redacted>", text);
        var error = JsonElement.Parse(text);
        Assert.Equal(number, error.GetProperty("sqlErrorNumber").GetInt32());
        Assert.Equal(7, error.GetProperty("lineNumber").GetInt32());
        return error;
    }

    private sealed class OfflineReader : IWindowsCredentialReader
    {
        public WindowsCredential ReadGenericCredential(string target) => throw new InvalidOperationException();
    }
}
