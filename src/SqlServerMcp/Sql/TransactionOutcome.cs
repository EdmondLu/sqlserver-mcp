using System.Data.Common;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

internal static class TransactionOutcome
{
    internal const string ReadIdSql =
        "SELECT CASE WHEN @@TRANCOUNT = 1 AND XACT_STATE() = 1 THEN CURRENT_TRANSACTION_ID() END;";

    internal static SqlMcpException Changed(string errorCode) =>
        Unknown("transaction_state", new SqlMcpException(errorCode, "The transaction ended or changed unexpectedly."));

    internal static async Task CommitAsync(DbTransaction transaction)
    {
        if (transaction.Connection is null)
            throw Changed(ErrorCodes.SqlGuardRejected);

        try
        {
            // Observe cancellation before the decision, never during finalization.
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Even successful cleanup cannot establish whether the commit reached the server.
            var cleanupFailure = await TryRollbackAsync(transaction);
            throw Unknown("commit", ex, cleanupFailure);
        }
    }

    internal static async Task RollbackAsync(DbTransaction transaction, Exception? original = null)
    {
        if (original is null && transaction.Connection is null)
            throw Changed(ErrorCodes.SqlGuardRejected);

        var failure = await TryRollbackAsync(transaction);
        if (failure is not null && original is not SqlMcpException { ErrorCode: ErrorCodes.TransactionOutcomeUnknown })
            throw Unknown("rollback", original ?? failure, failure);
    }

    internal static async Task<Exception?> TryRollbackAsync(DbTransaction transaction)
    {
        try
        {
            // A detached SqlTransaction can accept Rollback as a no-op.
            if (transaction.Connection is null)
                return new InvalidOperationException("The transaction is no longer attached to its connection.");

            await transaction.RollbackAsync(CancellationToken.None);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    internal static string Classify(Exception error) => Describe(error).Code;

    private static (string Code, int? Number, int? Line) Describe(Exception error)
    {
        if (error is SqlMcpException mcp)
            return (mcp.ErrorCode, mcp.SqlErrorNumber, mcp.LineNumber);
        if (error is OperationCanceledException)
            return (ErrorCodes.SqlTimeout, null, null);
        if (!WriteCommands.TryGetSqlError(error, out var number, out var line))
            return (ErrorCodes.UnknownError, null, null);

        var code = number switch
        {
            -2 => ErrorCodes.SqlTimeout,
            1222 => ErrorCodes.SqlLockTimeout,
            _ => Core.SqlErrorCatalog.ClassifySqlError(number)
        };
        return (code, number, line);
    }

    internal static SqlMcpException Unknown(string stage, Exception original, Exception? rollbackFailure = null)
    {
        const string hint = "Do not retry automatically. Verify the actual database state and any external effects first.";
        var mcp = original as SqlMcpException;
        var (code, number, line) = Describe(original);
        return new SqlMcpException(
            ErrorCodes.TransactionOutcomeUnknown,
            $"Transaction outcome is unknown. {original.Message}",
            mcp?.Detail, hint, original, number, line,
            suggestions: [hint],
            errorDetails: new
            {
                stage,
                transactionOutcome = "unknown",
                rollbackConfirmed = false,
                retryable = false,
                originalErrorCode = code,
                originalErrorDetails = mcp?.ErrorDetails,
                rollbackError = rollbackFailure?.Message
            });
    }
}
