using System.Data.Common;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

internal sealed record GuardedDataChange(int Line, string Operation, string Target, long AffectedRows);

internal static class GuardedDataTransaction
{
    internal static async Task<GuardedDataChange[]> ApplyAsync(
        GuardedDataPlan plan, int maxAffectedRows,
        Func<GuardedDataStatement, CancellationToken, Task<object?>> execute,
        CancellationToken cancellationToken)
    {
        var changes = new GuardedDataChange[plan.Statements.Length];
        long remaining = maxAffectedRows;
        for (var i = 0; i < plan.Statements.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var statement = plan.Statements[i];
            var result = await execute(statement, cancellationToken);
            if (result is not long rows || rows < 0)
            {
                throw new SqlMcpException(ErrorCodes.SqlGuardRejected,
                    "The direct affected row count could not be verified.", lineNumber: statement.Line);
            }

            if (rows > remaining)
            {
                throw new SqlMcpException(ErrorCodes.SqlGuardRejected,
                    $"Statement {i + 1} exceeded the batch limit of {maxAffectedRows} direct changes.",
                    detail: $"Remaining: {remaining}, affected: {rows}.", lineNumber: statement.Line);
            }

            remaining -= rows;
            changes[i] = new GuardedDataChange(statement.Line, statement.Operation.ToString(), statement.Target, rows);
        }

        return changes;
    }

    internal static async Task<object> RunAsync(
        DbTransaction transaction, bool rollbackOnly, Func<Task<object>> work, CancellationToken cancellationToken)
    {
        object result;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            result = await work();
            cancellationToken.ThrowIfCancellationRequested();
            if (!rollbackOnly)
            {
                // Cancellation is observed up to the commit decision. Do not cancel finalization.
                await transaction.CommitAsync(CancellationToken.None);
            }
        }
        catch
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is InvalidOperationException or DbException)
            {
                // XACT_ABORT or a lost connection may already have ended the transaction.
                // Preserve the original failure and never report a successful rollback here.
            }
            throw;
        }

        if (rollbackOnly)
        {
            // A preview is successful only after the server acknowledges the rollback.
            await transaction.RollbackAsync(CancellationToken.None);
        }
        return result;
    }
}
