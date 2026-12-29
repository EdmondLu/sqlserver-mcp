using System.Data.Common;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.DataAccess;

internal interface ISingleRowQuery
{
    Task<T?> ReadFirstAsync<T>(string sql, Func<DbDataReader, T> map, CancellationToken cancellationToken)
        where T : class;
}

// One catalog for the lifetime of a target. Ordinary reads honor the configured
// ApplicationIntent. Only the guarded write paths request the separate write pool.
internal sealed class TargetSqlExecutor(CompiledTarget target, IWindowsCredentialReader reader)
    : ISingleRowQuery, IWriteConnections
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WindowsCredential? _credential;
    private volatile string? _read;
    private volatile string? _write;

    public CompiledTarget Target { get; } = target;
    public SqlEndpoint Endpoint => Target.Endpoint;
    public string? CachedUserName => _credential?.UserName;
    public int CredentialReadCount { get; private set; }

    internal Task<string> ReadConnectionStringAsync(CancellationToken token) => ConnectionStringAsync(false, token);

    internal Task<string> DeploymentConnectionStringAsync(string database, CancellationToken token)
    {
        Target.RequireDeployment(database);
        return ConnectionStringAsync(true, token);
    }

    internal async Task<SqlConnection> OpenReadAsync(CancellationToken token) =>
        await OpenAsync(await ReadConnectionStringAsync(token), token);

    async Task<DbConnection> IWriteConnections.OpenInspectionAsync(string database, CancellationToken token)
    {
        Target.RequireDeployment(database);
        return await OpenReadAsync(token);
    }

    async Task<DbConnection> IWriteConnections.OpenDeploymentAsync(string database, CancellationToken token) =>
        await OpenAsync(await DeploymentConnectionStringAsync(database, token), token);

    async Task<DbConnection> IWriteConnections.OpenDataAsync(SqlPermission required, CancellationToken token)
    {
        if ((required & DatabasePolicy.DataMask) == 0 ||
            (required & ~(DatabasePolicy.DataMask | SqlPermission.Select)) != 0 || !Target.Policy.Has(required))
            throw new SqlMcpException(ErrorCodes.SqlGuardRejected, "Data operation is not allowed by this profile.");
        return await OpenAsync(await ConnectionStringAsync(true, token), token);
    }

    void IWriteConnections.RetireDataPool(DbConnection connection) => WriteCommands.ClearPool(connection);

    private async Task<string> ConnectionStringAsync(bool write, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if ((write ? _write : _read) is { } cached) return cached;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if ((write ? _write : _read) is { } current) return current;
            if (_credential is null)
            {
                _credential = reader.ReadGenericCredential(Endpoint.CredentialId);
                CredentialReadCount++;
            }
            var application = $"SqlServerMcp:{Endpoint.Id.Connection}";
            var builder = new SqlConnectionStringBuilder
            {
                DataSource = Endpoint.Server,
                InitialCatalog = Endpoint.Id.Database,
                UserID = _credential.UserName,
                Password = _credential.Password,
                ConnectTimeout = Endpoint.ConnectTimeoutSeconds,
                Encrypt = Endpoint.Encrypt,
                TrustServerCertificate = Endpoint.TrustServerCertificate,
                Pooling = true,
                ApplicationName = write ? application + " Deploy" : application
            };
            if (write) builder.ApplicationIntent = ApplicationIntent.ReadWrite;
            else if (Endpoint.ApplicationIntent.Equals("ReadOnly", StringComparison.OrdinalIgnoreCase))
                builder.ApplicationIntent = ApplicationIntent.ReadOnly;
            var built = builder.ConnectionString;
            if (write) _write = built;
            else _read = built;
            return built;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<SqlConnection> OpenAsync(string connectionString, CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch (Exception ex)
        {
            await connection.DisposeAsync();
            if (ex is SqlException sql)
                throw SqlConnectionFailure.Create(sql.Errors.Cast<SqlError>().Select(error => error.Number), sql);
            throw;
        }
    }

    public async Task<T?> ReadFirstAsync<T>(string sql, Func<DbDataReader, T> map,
        CancellationToken cancellationToken) where T : class
    {
        // Open failures already carry a connection-stage diagnosis. Only map command failures here.
        await using var connection = await OpenReadAsync(cancellationToken);
        try
        {
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = Endpoint.CommandTimeoutSeconds };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken) ? map(reader) : null;
        }
        catch (SqlException ex)
        {
            throw CommandFailure(ex.Number, ex.LineNumber, ex);
        }
    }

    internal static SqlMcpException CommandFailure(int number, int line, Exception cause)
    {
        var (code, message) = number switch
        {
            -2 => (ErrorCodes.SqlTimeout, "SQL command timed out."),
            1222 => (ErrorCodes.SqlLockTimeout, "SQL lock timeout."),
            _ => (SqlErrorCatalog.ClassifySqlError(number), cause.Message)
        };
        return new SqlMcpException(code, message, cause.Message, innerException: cause,
            sqlErrorNumber: number, lineNumber: line);
    }

    internal void Reload()
    {
        _gate.Wait();
        try
        {
            foreach (var value in new[] { _read, _write })
            {
                if (value is null) continue;
                using var connection = new SqlConnection(value);
                SqlConnection.ClearPool(connection);
            }
        }
        finally
        {
            _read = _write = null;
            _credential = null;
            _gate.Release();
        }
    }
}
