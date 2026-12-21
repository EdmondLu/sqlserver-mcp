using SqlServerMcp.Infrastructure;
using SqlServerMcp.Tools;

namespace SqlServerMcp.Tests;

public sealed class SqlErrorClassificationTests
{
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
        Assert.Equal(expected, SqlServerToolService.ClassifySqlError(number));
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
        var code = SqlServerToolService.ClassifySqlError(number);
        Assert.Equal(expected, code);
        Assert.Contains(hint, SqlServerToolService.BuildSqlErrorHint(code), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(SqlServerToolService.BuildSqlErrorSuggestions(code),
            suggestion => suggestion.Contains(action, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void KnownFailures_ReturnHintsThatAvoidRepeatingTheSameQuery()
    {
        Assert.Contains("CASE WHEN ISJSON", SqlServerToolService.BuildSqlErrorHint(ErrorCodes.SqlInvalidJson));
        Assert.Contains("TRY_CONVERT", SqlServerToolService.BuildSqlErrorHint(ErrorCodes.SqlTypeConversionError));
        Assert.Contains("COLLATE", SqlServerToolService.BuildSqlErrorHint(ErrorCodes.SqlCollationConflict));
        Assert.Contains("OPENQUERY", SqlServerToolService.BuildSqlErrorHint(ErrorCodes.SqlLinkedServerError));
        Assert.Contains("get_callees", SqlServerToolService.BuildSqlErrorHint(ErrorCodes.SqlFunctionExecutionRestricted));
        var connHint = SqlServerToolService.BuildSqlErrorHint(ErrorCodes.SqlConnectionFailed);
        Assert.Contains("Stop retrying", connHint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("内网/VPN", connHint, StringComparison.Ordinal);
    }
}
