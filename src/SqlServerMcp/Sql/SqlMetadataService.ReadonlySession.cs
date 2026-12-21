using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

public sealed partial class SqlMetadataService
{
    internal static IReadOnlyDictionary<string, object?>? ValidateSessionContext(
        IReadOnlyDictionary<string, object?>? values)
    {
        if (values is null || values.Count == 0)
        {
            return null;
        }

        if (values.Count > 20)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "sessionContext accepts at most 20 entries.");
        }

        var normalized = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, raw) in values)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
            {
                throw new SqlMcpException(ErrorCodes.ConfigInvalid, "sessionContext keys must be nonblank and at most 128 characters.");
            }

            if (raw is JsonElement { ValueKind: JsonValueKind.Undefined })
            {
                throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Undefined sessionContext value.");
            }

            var value = NormalizeParameterValue(raw);
            normalized[key] = value switch
            {
                null => null,
                string text when text.Length <= 4000 => text,
                bool or byte or short or int or long or decimal => value,
                sbyte or ushort or uint => Convert.ToInt64(value),
                ulong number => (decimal)number,
                float number when float.IsFinite(number) => number,
                double number when double.IsFinite(number) => number,
                _ => throw new SqlMcpException(ErrorCodes.ConfigInvalid,
                    "sessionContext values must be null, boolean, finite numbers or strings of at most 4000 characters.")
            };
        }

        return normalized;
    }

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
