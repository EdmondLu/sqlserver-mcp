using Microsoft.Data.SqlClient;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.DataAccess;

// Open failures have already been classified by TargetSqlExecutor. Only translate driver
// exceptions that escape a command, retaining line numbers and the SHOWPLAN-specific hint.
internal static class SqlCommandFailure
{
    internal static SqlMcpException Map(Exception error)
    {
        if (error is SqlMcpException known) return known;
        if (error is OperationCanceledException)
            return new SqlMcpException(ErrorCodes.SqlTimeout, "Operation was cancelled.", error.Message);
        if (error is not SqlException sql)
            return new SqlMcpException(ErrorCodes.UnknownError, "Unexpected MCP tool error.", error.Message);
        return FromCommand(sql.Number, sql.LineNumber, sql);
    }

    internal static SqlMcpException FromCommand(int number, int line, Exception cause)
    {
        // A quoted column or object can itself be named SHOWPLAN. A recognized SQL
        // error takes precedence over keyword matching in the provider message.
        if (number is not (-2 or 1222) &&
            SqlErrorCatalog.ClassifySqlError(number) is ErrorCodes.SqlServerPermissionRequired or ErrorCodes.UnknownError &&
            cause.Message.Contains("SHOWPLAN", StringComparison.OrdinalIgnoreCase))
            return new SqlMcpException(ErrorCodes.ShowplanPermissionRequired, "SQL Server denied SHOWPLAN permission.",
                cause.Message, "Grant SHOWPLAN to the MCP login, for example: GRANT SHOWPLAN TO [readonly_user];",
                cause, number, line);
        return TargetSqlExecutor.CommandFailure(number, line, cause);
    }
}
