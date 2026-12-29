using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.DataAccess;

internal sealed record LowCodeParameter(string ParameterName, SqlDbType SqlDbType, object Value, int Size = 0);

// Only built-in, parameterized reads. The caller cannot select a different target,
// obtain a connection, set a transaction or ask for a write connection.
internal interface ILowCodeReader
{
    Task<List<T>> ReadAsync<T>(string sql, IReadOnlyList<LowCodeParameter> parameters,
        Func<DbDataReader, T> map, CancellationToken cancellationToken);
}

internal sealed class LowCodeReader(Func<CancellationToken, Task<SqlConnection>> openRead, LimitOptions limits)
    : ILowCodeReader
{
    public async Task<List<T>> ReadAsync<T>(string sql, IReadOnlyList<LowCodeParameter> parameters,
        Func<DbDataReader, T> map, CancellationToken cancellationToken)
    {
        await using var connection = await openRead(cancellationToken);
        try
        {
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = limits.CommandTimeoutSeconds };
            foreach (var parameter in parameters)
                command.Parameters.Add(new SqlParameter(parameter.ParameterName, parameter.SqlDbType, parameter.Size)
                    { Value = parameter.Value });

            var rows = new List<T>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                rows.Add(map(reader));
            return rows;
        }
        catch (SqlException ex) when (ex.Number == -2)
        {
            throw new SqlMcpException(ErrorCodes.SqlTimeout, "SQL command timed out.", ex.Message,
                SqlErrorCatalog.BuildSqlErrorHint(ErrorCodes.SqlTimeout), ex, ex.Number, ex.LineNumber,
                SqlErrorCatalog.BuildSqlErrorSuggestions(ErrorCodes.SqlTimeout, limits.MaxCommandTimeoutSeconds));
        }
        catch (SqlException ex) when (ex.Number == 1222)
        {
            throw new SqlMcpException(ErrorCodes.SqlLockTimeout, "SQL lock timeout.", ex.Message, null, ex);
        }
        catch (SqlException ex)
        {
            throw TargetSqlExecutor.CommandFailure(ex.Number, ex.LineNumber, ex);
        }
    }
}
