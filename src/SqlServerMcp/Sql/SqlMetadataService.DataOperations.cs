using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

public sealed partial class SqlMetadataService
{
    public async Task<object> ExecuteDmlAsync(string sql, bool dryRun, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var plan = GuardedDataSql.Authorize(sql, _options.Policy);
        var limit = _options.Policy!.MaxAffectedRows;
        return await InDataTransactionAsync(plan.Required, dryRun, async (connection, transaction, token) =>
        {
            await using (var verify = CreateCommand(connection, string.Empty))
            {
                verify.Transaction = transaction;
                ConfigureTargetCheck(verify, plan);
                if (await verify.ExecuteScalarAsync(token) is not 1)
                {
                    throw new SqlMcpException(ErrorCodes.SqlGuardRejected,
                        "Every write must target a visible local user table. Views, synonyms and external tables are not supported.");
                }
            }

            var changes = await GuardedDataTransaction.ApplyAsync(plan, limit, ExecuteAsync, token);
            return new
            {
                connection = _options.ConnectionName,
                database = _options.Database,
                dryRun,
                rolledBack = dryRun,
                affectedRows = changes.Sum(change => change.AffectedRows),
                maxAffectedRows = limit,
                statements = changes,
                warning = "Counts cover direct DML only. Rollback cannot undo external effects or identity allocation."
            };

            async Task<object?> ExecuteAsync(GuardedDataStatement statement, CancellationToken ct)
            {
                await using var command = CreateCommand(connection, string.Empty);
                command.Transaction = transaction;
                var count = ConfigureCountedDml(command, statement);
                await command.ExecuteNonQueryAsync(ct);
                return count.Value;
            }
        }, cancellationToken);
    }

    internal static void ConfigureTargetCheck(SqlCommand command, GuardedDataPlan plan)
    {
        // A two-part identifier can still name a synonym for a remote object. Check all
        // resolved targets in one round trip before the first change, including on dry runs.
        var placeholders = new List<string>();
        foreach (var name in plan.Statements.Select(s => s.Target).Distinct(StringComparer.Ordinal))
        {
            var parameter = $"@target{placeholders.Count}";
            // Two bracketed sysnames, allowing for every closing bracket to be doubled.
            command.Parameters.Add(parameter, SqlDbType.NVarChar, 2 * (128 * 2 + 2) + 1).Value = name;
            placeholders.Add($"({parameter})");
        }
        command.CommandText = $"""
            SELECT CASE WHEN COUNT_BIG(*) = {placeholders.Count} THEN 1 ELSE 0 END
            FROM (VALUES {string.Join(", ", placeholders)}) AS targets(qualified_name)
            JOIN sys.tables AS t ON t.object_id = OBJECT_ID(targets.qualified_name, N'U')
            WHERE t.is_ms_shipped = 0 AND t.is_external = 0;
            """;
    }

    internal static SqlParameter ConfigureCountedDml(SqlCommand command, GuardedDataStatement statement)
    {
        // The driver total can include triggers, and NOCOUNT can suppress it entirely.
        // No intervening statement is allowed between the validated DML and ROWCOUNT_BIG().
        command.CommandText = statement.Sql + "\n;SET @__directRows = ROWCOUNT_BIG();";
        var count = command.Parameters.Add("@__directRows", SqlDbType.BigInt);
        count.Direction = ParameterDirection.Output;
        return count;
    }

    public async Task<object> ExecuteProcedureAsync(
        string procedure, JsonElement? parameters, bool rollbackOnly, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var call = GuardedDataProcedure.Authorize(procedure, parameters, _options.Policy);
        return await InDataTransactionAsync(SqlPermission.Execute, rollbackOnly, async (connection, transaction, token) =>
        {
            await VerifyLocalProcedureAsync(connection, transaction, call, token);
            await using var command = CreateCommand(connection, string.Empty);
            command.Transaction = transaction;
            var status = call.ConfigureCommand(command);
            object[] sets;
            await using (var reader = await command.ExecuteReaderAsync(token))
            {
                sets = await ReadProcedureResultsAsync(reader, token);
            }

            return new
            {
                connection = _options.ConnectionName,
                database = _options.Database,
                procedure = $"{call.Schema}.{call.Name}",
                rollbackOnly,
                rolledBack = rollbackOnly,
                returnCode = status.Value,
                resultSets = sets,
                warning = "EXECUTE can cause indirect writes outside the DML row limit. Rollback cannot undo external effects or work committed by the procedure."
            };
        }, cancellationToken);
    }

    private async Task VerifyLocalProcedureAsync(
        SqlConnection connection, SqlTransaction transaction, GuardedDataProcedure call, CancellationToken token)
    {
        // Schema grants must not cover synonyms, system procedures or the sp_ fallback to master.
        const string sql = """
            SELECT 1 FROM sys.procedures AS p
            JOIN sys.schemas AS s ON s.schema_id = p.schema_id
            WHERE s.name = @schema AND p.name = @name AND p.type = 'P' AND p.is_ms_shipped = 0
              AND NOT EXISTS (SELECT 1 FROM sys.system_objects AS o WHERE o.name = p.name);
            """;
        await using var command = CreateCommand(connection, sql);
        command.Transaction = transaction;
        command.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = call.Schema;
        command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = call.Name;
        if (await command.ExecuteScalarAsync(token) is not 1)
        {
            throw new SqlMcpException(ErrorCodes.SqlGuardRejected,
                "Could not verify a local, non-system T-SQL procedure in the selected database.");
        }
    }

    internal async Task<object[]> ReadProcedureResultsAsync(DbDataReader reader, CancellationToken token)
    {
        const int maxSets = 64;
        var sets = new List<object>();
        var remaining = _options.Limits.MaxRows;
        long estimatedBytes = 0;
        do
        {
            if (reader.FieldCount <= 0)
            {
                continue;
            }

            if (sets.Count >= maxSets)
            {
                throw new SqlMcpException(ErrorCodes.ResultTooLarge, $"Procedure returned more than {maxSets} result sets.");
            }

            var set = await ReadResultSetAsync(reader, remaining, 0, false, "objects", estimatedBytes, token);
            sets.Add(set.ToBatchResultSet(sets.Count, remaining, _options.Limits.MaxTextLength));
            remaining -= set.Rows.Count;
            estimatedBytes = set.EstimatedBytes;
        }
        while (await reader.NextResultAsync(token));
        return sets.ToArray();
    }

    private async Task<object> InDataTransactionAsync(SqlPermission required, bool rollbackOnly,
        Func<SqlConnection, SqlTransaction, CancellationToken, Task<object>> work, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var connection = await _connectionFactory.OpenDataConnectionAsync(required, cancellationToken);
        if (!string.Equals(connection.Database, _options.Database, StringComparison.Ordinal))
        {
            throw new SqlMcpException(ErrorCodes.SqlGuardRejected, "The data connection opened a different database.");
        }

        // Bound the whole operation as well as each individual command. Splitting the
        // batch for accounting must not multiply the configured timeout by its length.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.Limits.CommandTimeoutSeconds));
        var token = timeout.Token;
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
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
                SqlConnection.ClearPool(connection);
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
            var setup = $"SET XACT_ABORT ON; SET NOCOUNT ON; SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON; SET LOCK_TIMEOUT {_options.Limits.LockTimeoutMs};";
            await using var state = CreateCommand(connection, setup + check);
            state.Transaction = transaction;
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

            EnsureQueryResultBudget(result, "Reduce the data operation or the returned procedure results.");
            return result;
        }
    }
}
