using System.Data;
using Microsoft.Data.SqlClient;

namespace SqlServerMcp.Sql;

public sealed partial class SqlMetadataService
{
    // The caller owns the connection and disposes this scope after the reader, before returning it to the pool.
    internal class ReadonlySession(SqlConnection connection, int timeout) : IAsyncDisposable
    {
        private readonly List<string> _keys = [];
        private bool _showplan;
        internal SqlTransaction? Transaction { get; private set; }

        internal async Task StartAsync(IReadOnlyDictionary<string, object?>? context, CancellationToken token,
            bool batch = false, bool showplan = false)
        {
            if (batch || context is { Count: > 0 })
            {
                await BeginAsync(token);
            }

            if (context is not null)
            {
                foreach (var (key, value) in context)
                {
                    // A cancellation can arrive after the server has already applied the key.
                    _keys.Add(key);
                    await SetContextAsync(key, value, token);
                }
            }

            if (showplan)
            {
                _showplan = true;
                await ExecuteAsync(new SqlCommand("SET SHOWPLAN_XML ON;"), token);
            }
        }

        private Task SetContextAsync(string key, object? value, CancellationToken token)
        {
            var command = new SqlCommand("EXEC sys.sp_set_session_context @key = @k, @value = @v, @read_only = 0;");
            command.Parameters.Add("@k", SqlDbType.NVarChar, 128).Value = key;
            command.Parameters.AddWithValue("@v", value ?? DBNull.Value);
            return ExecuteAsync(command, token);
        }

        protected virtual async Task BeginAsync(CancellationToken token)
        {
            Transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        }

        protected virtual async Task ExecuteAsync(SqlCommand command, CancellationToken token)
        {
            await using (command)
            {
                command.Connection = connection;
                command.Transaction = Transaction;
                command.CommandTimeout = timeout;
                await command.ExecuteNonQueryAsync(token);
            }
        }

        protected virtual async Task RollbackAsync()
        {
            if (Transaction is { } transaction)
            {
                Transaction = null;
                await using (transaction)
                {
                    if (transaction.Connection is not null)
                    {
                        await transaction.RollbackAsync(CancellationToken.None);
                    }
                }
            }
        }

        protected virtual void DiscardPool() => SqlConnection.ClearPool(connection);

        public async ValueTask DisposeAsync()
        {
            try
            {
                try
                {
                    if (_showplan)
                    {
                        await ExecuteAsync(new SqlCommand("SET SHOWPLAN_XML OFF;"), CancellationToken.None);
                    }
                }
                finally
                {
                    await RollbackAsync();
                }

                // SESSION_CONTEXT survives rollback. Clear it outside the transaction, even on cancellation.
                foreach (var key in _keys)
                {
                    await SetContextAsync(key, null, CancellationToken.None);
                }
            }
            catch
            {
                // ClearPool also marks checked-out connections for disposal on close.
                DiscardPool();
                throw;
            }
        }
    }
}
