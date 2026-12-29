using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;
using SqlServerMcp.DataAccess;

namespace SqlServerMcp.Sql;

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

public sealed partial class SqlMetadataService : IReadonlyQueryReader
{
    internal SqlServerMcpOptions QueryOptions => _options;
    internal ReadonlySqlGuard QueryGuard => _sqlGuard;
    internal string QueryDatabase => _connectionFactory.CurrentDatabase;
    internal string? QueryLogin => _connectionFactory.CachedUserName;

    async Task<T> IReadonlyQueryReader.ReadAsync<T>(ReadonlyQueryCommand request, Func<DbDataReader, Task<T>> consume,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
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
        return QueryAsync(sql, arguments.Select(Bind), map, cancellationToken, sessionContext: sessionContext);

        static SqlParameter Bind(QueryArgument arg)
        {
            var parameter = new SqlParameter(arg.Name, arg.Type) { Value = arg.Value ?? DBNull.Value };
            if (arg.Size is int size) parameter.Size = size;
            return parameter;
        }
    }
}
