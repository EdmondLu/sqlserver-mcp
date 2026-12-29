using System.Data.Common;
using SqlServerMcp.Configuration;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

internal delegate Task<(object? ReturnCode, object[] ResultSets)> ProcedureRpc(
    DbConnection connection, DbTransaction transaction, GuardedDataProcedure call, CancellationToken token);

public sealed partial class SqlMetadataService : IWriteConnections
{
    internal SqlServerMcpOptions WriteOptions => _options;

    async Task<DbConnection> IWriteConnections.OpenDataAsync(SqlPermission required, CancellationToken token) =>
        await _connectionFactory.OpenDataConnectionAsync(required, token);

    void IWriteConnections.RetireDataPool(DbConnection connection) => WriteCommands.ClearPool(connection);

    internal async Task<(object? ReturnCode, object[] ResultSets)> ExecuteProcedureRpcAsync(
        DbConnection connection, DbTransaction transaction, GuardedDataProcedure call, CancellationToken token)
    {
        await using var command = WriteCommands.Create(connection, transaction, string.Empty, _options.Limits.CommandTimeoutSeconds);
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
}
