using System.Data.Common;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Features.Queries;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Features.Writes;

internal delegate Task<(object? ReturnCode, object[] ResultSets)> ProcedureRpc(
    DbConnection connection, DbTransaction transaction, GuardedDataProcedure call, CancellationToken token);

internal sealed class ProcedureExecutor(ExecutionLimits limits, ResultSetReader results)
{
    internal async Task<(object? ReturnCode, object[] ResultSets)> ExecuteProcedureRpcAsync(
        DbConnection connection, DbTransaction transaction, GuardedDataProcedure call, CancellationToken token)
    {
        await using var command = WriteCommands.Create(connection, transaction, string.Empty, limits.CommandTimeoutSeconds);
        var status = WriteCommands.ConfigureRpc(command, call.Schema, call.Name, call.Parameters);
        object[] sets;
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            sets = await ReadProcedureResultsAsync(reader, token);
        }

        // The return value is available only once the reader closes.
        return (status.Value, sets);
    }

    internal async Task<object[]> ReadProcedureResultsAsync(DbDataReader reader, CancellationToken token)
    {
        const int maxSets = 64;
        var sets = new List<object>();
        var remaining = limits.MaxRows;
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

            var set = await results.ReadResultSetAsync(reader, remaining, 0, false, "objects", estimatedBytes, token);
            sets.Add(set.ToBatchResultSet(sets.Count, remaining, limits.MaxTextLength));
            remaining -= set.Rows.Count;
            estimatedBytes = set.EstimatedBytes;
        }
        while (await reader.NextResultAsync(token));
        return sets.ToArray();
    }
}
