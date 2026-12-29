using System.Net.Sockets;
using System.Security.Authentication;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Tests;

public sealed class SqlErrorClassificationTests
{
    [Theory]
    [InlineData(207, "Invalid column name 'SHOWPLAN'.", ErrorCodes.SqlInvalidColumn)]
    [InlineData(208, "Invalid object name 'dbo.SHOWPLAN'.", ErrorCodes.SqlInvalidObject)]
    [InlineData(262, "SHOWPLAN permission denied.", ErrorCodes.ShowplanPermissionRequired)]
    [InlineData(-2, "SHOWPLAN timeout.", ErrorCodes.SqlTimeout)]
    [InlineData(1222, "SHOWPLAN lock timeout.", ErrorCodes.SqlLockTimeout)]
    public void ShowplanTextCannotOverrideAnUnrelatedSqlError(int number, string message, string expected)
    {
        var failure = DataAccess.SqlCommandFailure.FromCommand(number, 7, new Exception(message));
        Assert.Equal(expected, failure.ErrorCode);
        Assert.Equal(number, failure.SqlErrorNumber);
        Assert.Equal(7, failure.LineNumber);
    }

    [Theory]
    [InlineData(4060, "database_unavailable", "数据库")]
    [InlineData(4064, "database_unavailable", "默认库")]
    [InlineData(916, "database_unavailable", "访问权限")]
    [InlineData(18470, "login_rejected", "禁用")]
    [InlineData(18487, "login_rejected", "过期")]
    [InlineData(18488, "login_rejected", "更改")]
    public void SpecificErrorsTakePriorityOverGenericLoginFailure(int number, string reason, string advice)
    {
        foreach (var errors in new[] { new[] { 18456, number }, new[] { number, 18456 } })
        {
            var error = SqlConnectionFailure.Create(errors);
            Assert.Equal(number, error.SqlErrorNumber);
            Assert.Equal(reason, Assert.IsType<SqlConnectionFailure>(error.ErrorDetails).Reason);
            Assert.Contains(advice, error.Hint);
            Assert.DoesNotContain("VPN", error.Hint);
        }
    }

    [Fact]
    public void ConnectionDiagnosticsUseTypedCausesWithoutGuessingFromErrorText()
    {
        var socket = new SocketException((int)SocketError.ConnectionRefused);
        var network = SqlConnectionFailure.Create([0], new Exception("provider", socket));
        Assert.Contains("VPN", network.Hint);
        var login = SqlConnectionFailure.Create([18456], socket);
        Assert.Contains("登录", login.Hint);
        Assert.DoesNotContain("VPN", login.Hint);
        var tls = SqlConnectionFailure.Create([-1], new Exception("provider", new AuthenticationException()));
        Assert.Equal("tls", Assert.IsType<SqlConnectionFailure>(tls.ErrorDetails).Reason);
        Assert.Contains("证书", tls.Hint);
        var unknown = SqlConnectionFailure.Create([], new Exception("VPN login failed"));
        Assert.Null(unknown.SqlErrorNumber);
        Assert.Equal("unknown", Assert.IsType<SqlConnectionFailure>(unknown.ErrorDetails).Reason);
        Assert.DoesNotContain("VPN", unknown.Hint);
        Assert.DoesNotContain(Core.SqlErrorCatalog.BuildSqlErrorSuggestions(ErrorCodes.SqlConnectionFailed),
            s => s.Contains("VPN", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(208, ErrorCodes.SqlInvalidObject)]
    [InlineData(207, ErrorCodes.SqlInvalidColumn)]
    [InlineData(2715, ErrorCodes.SqlInvalidType)]
    [InlineData(229, ErrorCodes.SqlServerPermissionRequired)]
    [InlineData(262, ErrorCodes.SqlServerPermissionRequired)]
    [InlineData(300, ErrorCodes.SqlServerPermissionRequired)]
    [InlineData(8144, ErrorCodes.SqlParameterMismatch)]
    [InlineData(102, ErrorCodes.SqlSyntaxError)]
    [InlineData(13609, ErrorCodes.SqlInvalidJson)]
    [InlineData(206, ErrorCodes.SqlTypeConversionError)]
    [InlineData(245, ErrorCodes.SqlTypeConversionError)]
    [InlineData(529, ErrorCodes.SqlTypeConversionError)]
    [InlineData(8114, ErrorCodes.SqlTypeConversionError)]
    [InlineData(8115, ErrorCodes.SqlTypeConversionError)]
    [InlineData(468, ErrorCodes.SqlCollationConflict)]
    [InlineData(4191, ErrorCodes.SqlCollationConflict)]
    [InlineData(7313, ErrorCodes.SqlLinkedServerError)]
    [InlineData(557, ErrorCodes.SqlFunctionExecutionRestricted)]
    [InlineData(50000, ErrorCodes.UnknownError)]
    public void ClassifySqlError_ReturnsActionableCode(int number, string expected)
    {
        Assert.Equal(expected, Core.SqlErrorCatalog.ClassifySqlError(number));
    }

    [Theory]
    [InlineData(8180, "SQL_REMOTE_PREPARE_FAILED", "OPENQUERY", "describe_table")]
    [InlineData(209, "SQL_AMBIGUOUS_COLUMN", "alias", "A.create_time")]
    [InlineData(130, "SQL_AGGREGATE_USAGE_ERROR", "aggregate", "CTE")]
    [InlineData(144, "SQL_AGGREGATE_USAGE_ERROR", "GROUP BY", "CROSS APPLY")]
    [InlineData(8124, "SQL_AGGREGATE_USAGE_ERROR", "outer", "CTE")]
    [InlineData(8711, "SQL_ORDERED_AGGREGATE_CONFLICT", "STRING_AGG", "WITHIN GROUP (ORDER BY")]
    [InlineData(9829, "SQL_STRING_AGG_OVERFLOW", "8,000 bytes", "NVARCHAR(MAX)")]
    [InlineData(1205, "SQL_DEADLOCK_VICTIM", "dirty reads", "Retry")]
    [InlineData(297, "SQL_SERVER_PERMISSION_REQUIRED", "health_check", "sqlServerEffectivePermissions")]
    [InlineData(8189, "SQL_SERVER_PERMISSION_REQUIRED", "sys.traces", "health_check")]
    public void FrequentErrors_ProvideSpecificRecoverySteps(int number, string expected, string hint, string action)
    {
        var code = Core.SqlErrorCatalog.ClassifySqlError(number);
        Assert.Equal(expected, code);
        Assert.Contains(hint, Core.SqlErrorCatalog.BuildSqlErrorHint(code), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Core.SqlErrorCatalog.BuildSqlErrorSuggestions(code),
            suggestion => suggestion.Contains(action, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void KnownFailures_ReturnHintsThatAvoidRepeatingTheSameQuery()
    {
        Assert.Contains("CASE WHEN ISJSON", Core.SqlErrorCatalog.BuildSqlErrorHint(ErrorCodes.SqlInvalidJson));
        Assert.Contains("TRY_CONVERT", Core.SqlErrorCatalog.BuildSqlErrorHint(ErrorCodes.SqlTypeConversionError));
        Assert.Contains("COLLATE", Core.SqlErrorCatalog.BuildSqlErrorHint(ErrorCodes.SqlCollationConflict));
        Assert.Contains("OPENQUERY", Core.SqlErrorCatalog.BuildSqlErrorHint(ErrorCodes.SqlLinkedServerError));
        Assert.Contains("get_callees", Core.SqlErrorCatalog.BuildSqlErrorHint(ErrorCodes.SqlFunctionExecutionRestricted));
        var connHint = Core.SqlErrorCatalog.BuildSqlErrorHint(ErrorCodes.SqlConnectionFailed);
        Assert.Contains("Stop retrying", connHint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("VPN", connHint, StringComparison.Ordinal);
    }
}
