using System.Data;
using System.Data.Common;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Features.Writes;

internal sealed class GuardedDataService(
    CompiledTarget options,
    IWriteConnections connections,
    ProcedureRpc executeRpc,
    Action<object, string?> ensureBudget)
{
    public async Task<object> ExecuteDmlAsync(string sql, bool dryRun, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var plan = GuardedDataSql.Authorize(sql, options.Policy);
        var limit = options.Policy.MaxAffectedRows;
        return await InDataTransactionAsync(plan.Required, dryRun, async (connection, transaction, token) =>
        {
            await using (var verify = CreateCommand(connection, transaction))
            {
                WriteCommands.ConfigureTargetCheck(verify, plan.Statements.Select(s => s.Target));
                if (await verify.ExecuteScalarAsync(token) is not 1)
                {
                    throw new SqlMcpException(ErrorCodes.SqlGuardRejected,
                        "Every write must target a visible local user table. Views, synonyms and external tables are not supported.");
                }
            }

            var changes = await GuardedDataTransaction.ApplyAsync(plan, limit, ExecuteAsync, token);
            return new
            {
                connection = options.ConnectionName,
                database = options.Database,
                dryRun,
                rolledBack = dryRun,
                affectedRows = changes.Sum(change => change.AffectedRows),
                maxAffectedRows = limit,
                statements = changes,
                warning = "Counts cover direct DML only. Rollback cannot undo external effects or identity allocation."
            };

            async Task<object?> ExecuteAsync(GuardedDataStatement statement, CancellationToken ct)
            {
                await using var command = CreateCommand(connection, transaction);
                var count = WriteCommands.ConfigureCountedDml(command, statement.Sql);
                await command.ExecuteNonQueryAsync(ct);
                return count.Value;
            }
        }, cancellationToken);
    }

    public async Task<object> ExecuteProcedureAsync(
        string procedure, JsonElement? parameters, bool rollbackOnly, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var call = GuardedDataProcedure.Authorize(procedure, parameters, options.Policy);
        return await InDataTransactionAsync(SqlPermission.Execute, rollbackOnly, async (connection, transaction, token) =>
        {
            await using (var verify = CreateCommand(connection, transaction))
            {
                WriteCommands.ConfigureProcedureCheck(verify, call.Schema, call.Name);
                if (await verify.ExecuteScalarAsync(token) is not 1)
                {
                    throw new SqlMcpException(ErrorCodes.SqlGuardRejected,
                        "Could not verify a local, non-system T-SQL procedure in the selected database.");
                }
            }

            var (returnCode, resultSets) = await executeRpc(connection, transaction, call, token);
            return new
            {
                connection = options.ConnectionName,
                database = options.Database,
                procedure = $"{call.Schema}.{call.Name}",
                rollbackOnly,
                rolledBack = rollbackOnly,
                returnCode,
                resultSets,
                warning = "EXECUTE can cause indirect writes outside the DML row limit. Rollback cannot undo external effects or work committed by the procedure."
            };
        }, cancellationToken);
    }

    private DbCommand CreateCommand(DbConnection connection, DbTransaction transaction, string sql = "") =>
        WriteCommands.Create(connection, transaction, sql, options.Limits.CommandTimeoutSeconds);

    private async Task<object> InDataTransactionAsync(SqlPermission required, bool rollbackOnly,
        Func<DbConnection, DbTransaction, CancellationToken, Task<object>> work, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var connection = await connections.OpenDataAsync(required, cancellationToken);
        if (!string.Equals(connection.Database, options.Database, StringComparison.Ordinal))
        {
            throw new SqlMcpException(ErrorCodes.SqlGuardRejected, "The data connection opened a different database.");
        }

        // Bound the whole operation as well as each individual command. Splitting the
        // batch for accounting must not multiply the configured timeout by its length.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.Limits.CommandTimeoutSeconds));
        var token = timeout.Token;
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, token);
        try
        {
            return await GuardedDataTransaction.RunAsync(transaction, rollbackOnly, ExecuteAsync, token);
        }
        catch (SqlMcpException ex) when (ex.ErrorCode == ErrorCodes.TransactionOutcomeUnknown)
        {
            // A procedure can end our transaction and start another one. The detached
            // SqlTransaction cannot roll that one back. A pooled session may otherwise
            // keep its locks until checkout. Mark it for discard before disposal.
            try
            {
                connections.RetireDataPool(connection);
            }
            catch (Exception cleanup)
            {
                Serilog.Log.Warning("Unable to retire the affected SQL write pool ({ErrorType})", cleanup.GetType().Name);
            }
            throw;
        }

        async Task<object> ExecuteAsync()
        {
            const string check = TransactionOutcome.ReadIdSql;
            var setup = $"SET XACT_ABORT ON; SET NOCOUNT ON; SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON; SET LOCK_TIMEOUT {options.Limits.LockTimeoutMs};";
            await using var state = CreateCommand(connection, transaction, setup + check);
            if (await state.ExecuteScalarAsync(token) is not long transactionId)
            {
                throw new SqlMcpException(ErrorCodes.SqlGuardRejected, "A committable local transaction is required.");
            }

            var result = await work(connection, transaction, token);
            state.CommandText = check;
            if (transaction.Connection == null || !transactionId.Equals(await state.ExecuteScalarAsync(token)))
            {
                throw TransactionOutcome.Changed(ErrorCodes.SqlGuardRejected);
            }

            ensureBudget(result, "Reduce the data operation or the returned procedure results.");
            return result;
        }
    }
}
