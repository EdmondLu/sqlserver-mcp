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
