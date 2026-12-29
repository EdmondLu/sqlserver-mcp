using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.DataAccess;

internal enum QueryReadMode { Query, Batch, Showplan, Lob }

internal sealed record ReadonlyQueryCommand(
    QueryReadMode Mode, string Sql, IReadOnlyList<UserSqlParameterSpec> Parameters,
    int TimeoutSeconds, IReadOnlyDictionary<string, object?>? SessionContext = null);

internal readonly record struct QueryArgument(string Name, SqlDbType Type, object? Value, int? Size = null);

// Consume streaming results inside their session. Generated metadata queries
// use the existing row mapper and its SQL error translation instead.
internal interface IReadonlyQueryReader
{
    Task<T> ReadAsync<T>(ReadonlyQueryCommand request, Func<DbDataReader, Task<T>> consume,
        CancellationToken cancellationToken);

    Task<List<T>> ReadRowsAsync<T>(string sql, QueryArgument[] arguments, Func<DbDataReader, T> map,
        CancellationToken cancellationToken, IReadOnlyDictionary<string, object?>? sessionContext = null);
}

internal sealed class SqlQueryReader(TargetSqlExecutor executor, int maxCommandTimeoutSeconds) : IReadonlyQueryReader
{
    internal bool UsesExecutor(TargetSqlExecutor candidate) => ReferenceEquals(executor, candidate);

    async Task<T> IReadonlyQueryReader.ReadAsync<T>(ReadonlyQueryCommand request, Func<DbDataReader, Task<T>> consume,
        CancellationToken cancellationToken)
    {
        await using var connection = await executor.OpenReadAsync(cancellationToken);
        await using var session = request.Mode == QueryReadMode.Lob ? null : new ReadonlySession(connection, request.TimeoutSeconds);
        if (session is not null)
        {
            await session.StartAsync(request.SessionContext, cancellationToken,
                batch: request.Mode == QueryReadMode.Batch, showplan: request.Mode == QueryReadMode.Showplan);
        }

        await using var command = CreateCommand(connection, request.Sql, request.TimeoutSeconds);
        command.Transaction = session?.Transaction;
        foreach (var parameter in request.Parameters.Select(CreateSqlParameter))
        {
            command.Parameters.Add(parameter);
        }

        var behavior = request.Mode == QueryReadMode.Lob ? CommandBehavior.SequentialAccess : CommandBehavior.Default;
        await using var reader = await command.ExecuteReaderAsync(behavior, cancellationToken);
        return await consume(reader);
    }

    Task<List<T>> IReadonlyQueryReader.ReadRowsAsync<T>(string sql, QueryArgument[] arguments, Func<DbDataReader, T> map,
        CancellationToken cancellationToken, IReadOnlyDictionary<string, object?>? sessionContext)
    {
        return QueryAsync(sql, arguments, map, cancellationToken, sessionContext: sessionContext);
    }

    private static SqlParameter Bind(QueryArgument arg)
    {
        var parameter = new SqlParameter(arg.Name, arg.Type) { Value = arg.Value ?? DBNull.Value };
        if (arg.Size is int size) parameter.Size = size;
        return parameter;
    }

    internal async Task<List<T>> QueryAsync<T>(
        string sql,
        IEnumerable<QueryArgument> parameters,
        Func<DbDataReader, T> map,
        CancellationToken cancellationToken,
        int? commandTimeoutSeconds = null,
        IReadOnlyDictionary<string, object?>? sessionContext = null)
    {
        try
        {
            await using var connection = await executor.OpenReadAsync(cancellationToken);
            await using var session = sessionContext is null ? null
                : new ReadonlySession(connection, commandTimeoutSeconds ?? executor.Endpoint.CommandTimeoutSeconds);
            if (session is not null)
            {
                await session.StartAsync(sessionContext, cancellationToken);
            }

            await using var command = CreateCommand(connection, sql, commandTimeoutSeconds);
            command.Transaction = session?.Transaction;
            foreach (var parameter in parameters)
            {
                command.Parameters.Add(Bind(parameter));
            }

            var rows = new List<T>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(map(reader));
            }

            return rows;
        }
        catch (SqlMcpException)
        {
            throw;
        }
        catch (SqlException ex) when (ex.Number == -2)
        {
            throw new SqlMcpException(ErrorCodes.SqlTimeout, "SQL command timed out.", ex.Message,
                Core.SqlErrorCatalog.BuildSqlErrorHint(ErrorCodes.SqlTimeout), ex, ex.Number, ex.LineNumber,
                Core.SqlErrorCatalog.BuildSqlErrorSuggestions(ErrorCodes.SqlTimeout, maxCommandTimeoutSeconds));
        }
        catch (SqlException ex) when (ex.Number == 1222)
        {
            throw new SqlMcpException(ErrorCodes.SqlLockTimeout, "SQL lock timeout.", ex.Message, null, ex);
        }
        catch (SqlException ex)
        {
            var errorCode = Core.SqlErrorCatalog.ClassifySqlError(ex.Number);
            throw new SqlMcpException(
                errorCode,
                ex.Message,
                ex.Message,
                null,
                ex,
                ex.Number,
                ex.LineNumber);
        }
    }

    internal SqlCommand CreateCommand(SqlConnection connection, string sql, int? commandTimeoutSeconds = null)
    {
        return new SqlCommand(sql, connection)
        {
            CommandTimeout = commandTimeoutSeconds ?? executor.Endpoint.CommandTimeoutSeconds
        };
    }

    private static SqlParameter CreateSqlParameter(UserSqlParameterSpec spec)
    {
        var parameter = new SqlParameter(spec.Name, spec.DbType)
        {
            Value = spec.Value ?? DBNull.Value
        };

        if (spec.Size is not null)
        {
            parameter.Size = spec.Size.Value;
        }

        if (spec.DbType == SqlDbType.Decimal)
        {
            parameter.Precision = 38;
            parameter.Scale = 10;
        }

        return parameter;
    }

    internal static bool IsMetadataPermissionError(Exception error)
        => error is SqlException { Number: 229 or 230 or 297 or 300 };
}
