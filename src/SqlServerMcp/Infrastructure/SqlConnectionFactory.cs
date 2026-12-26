using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;

namespace SqlServerMcp.Infrastructure;

public sealed class SqlConnectionFactory
{
    internal const string ConnectionFailedHint =
        "Stop retrying on SQL_CONNECTION_FAILED and immediately ask the user to check intranet/VPN connectivity. 连接失败时停止重试，立即提醒用户检查内网/VPN 状态。Check server/database config, network reachability, and Credential Manager target.";

    internal const string ReadWriteConnectionFailedHint =
        "Stop retrying on SQL_CONNECTION_FAILED and immediately ask the user to check intranet/VPN connectivity. 连接失败时停止重试，立即提醒用户检查内网/VPN 状态。Check server/database config, writableDatabases policy, network reachability, and Credential Manager target.";

    private readonly AsyncLocal<string?> _ambientDatabase = new();
    private readonly SqlServerMcpOptions _options;
    private readonly IWindowsCredentialReader _credentialReader;
    private readonly SemaphoreSlim _connectionStringLock = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _cachedConnectionStrings = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _cachedReadWriteConnectionStrings = new(StringComparer.OrdinalIgnoreCase);
    private WindowsCredential? _cachedCredential;

    public SqlConnectionFactory(SqlServerMcpOptions options, IWindowsCredentialReader credentialReader)
    {
        _options = options;
        _credentialReader = credentialReader;
    }

    public int CredentialReadCount { get; private set; }

    public string? CachedUserName { get; private set; }

    public string CurrentDatabase => _options.ResolveAllowedDatabase(_ambientDatabase.Value);

    public IDisposable UseDatabase(string? database)
    {
        var resolved = _options.ResolveAllowedDatabase(database, _ambientDatabase.Value);
        var prior = _ambientDatabase.Value;
        _ambientDatabase.Value = resolved;
        return new DatabaseScope(_ambientDatabase, prior);
    }

    public async Task<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        return await OpenConnectionAsync(CurrentDatabase, cancellationToken);
    }

    public async Task<SqlConnection> OpenConnectionAsync(string? database, CancellationToken cancellationToken)
    {
        var connectionString = await GetConnectionStringAsync(database, cancellationToken);
        var connection = new SqlConnection(connectionString);

        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch (SqlException ex)
        {
            await connection.DisposeAsync();
            throw new SqlMcpException(
                ErrorCodes.SqlConnectionFailed,
                "Failed to connect to SQL Server.",
                ex.Message,
                ConnectionFailedHint,
                ex);
        }
    }

    private string AppName(bool write)
    {
        var prefix = _options.Policy is null ? "Codex SqlServerMcp" : $"SqlServerMcp:{_options.ConnectionName}";
        return write ? prefix + " Deploy" : prefix;
    }

    internal async Task<SqlConnection> OpenDataConnectionAsync(SqlPermission required, CancellationToken cancellationToken)
    {
        if (_options.Policy is not { } policy || (required & DatabasePolicy.DataMask) == 0 ||
            (required & ~(DatabasePolicy.DataMask | SqlPermission.Select)) != 0 || !policy.Has(required) ||
            CurrentDatabase != _options.Database)
            throw new SqlMcpException(ErrorCodes.SqlGuardRejected, "Data operation is not allowed by this profile.");
        var cs = await BuildWriteStringAsync(_options.Database, cancellationToken);
        return await OpenWriteAsync(cs, cancellationToken);
    }

    public async Task<SqlConnection> OpenReadWriteConnectionAsync(string writableDatabase, CancellationToken cancellationToken)
    {
        var connectionString = await GetReadWriteConnectionStringAsync(writableDatabase, cancellationToken);
        return await OpenWriteAsync(connectionString, cancellationToken);
    }

    private static async Task<SqlConnection> OpenWriteAsync(string connectionString, CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(connectionString);

        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch (SqlException ex)
        {
            await connection.DisposeAsync();
            throw new SqlMcpException(
                ErrorCodes.SqlConnectionFailed,
                "Failed to open ReadWrite deployment connection to SQL Server.",
                ex.Message,
                ReadWriteConnectionFailedHint,
                ex);
        }
    }

    public async Task<string> GetConnectionStringAsync(CancellationToken cancellationToken)
    {
        return await GetConnectionStringAsync(CurrentDatabase, cancellationToken);
    }

    public async Task<string> GetConnectionStringAsync(string? database, CancellationToken cancellationToken)
    {
        var targetDatabase = _options.ResolveAllowedDatabase(database, _ambientDatabase.Value);
        if (_cachedConnectionStrings.TryGetValue(targetDatabase, out var cachedConnectionString))
        {
            return cachedConnectionString;
        }

        await _connectionStringLock.WaitAsync(cancellationToken);
        try
        {
            if (_cachedConnectionStrings.TryGetValue(targetDatabase, out cachedConnectionString))
            {
                return cachedConnectionString;
            }

            var credential = _cachedCredential;
            if (credential is null)
            {
                credential = _credentialReader.ReadGenericCredential(_options.CredentialTarget);
                _cachedCredential = credential;
                CredentialReadCount++;
            }

            CachedUserName = credential.UserName;

            var builder = new SqlConnectionStringBuilder
            {
                DataSource = _options.Server,
                InitialCatalog = targetDatabase,
                UserID = credential.UserName,
                Password = credential.Password,
                ConnectTimeout = _options.Limits.ConnectTimeoutSeconds,
                Encrypt = _options.Connection.Encrypt,
                TrustServerCertificate = _options.Connection.TrustServerCertificate,
                Pooling = true,
                ApplicationName = AppName(write: false)
            };

            if (string.Equals(_options.Connection.ApplicationIntent, "ReadOnly", StringComparison.OrdinalIgnoreCase))
            {
                builder.ApplicationIntent = ApplicationIntent.ReadOnly;
            }

            var built = builder.ConnectionString;
            _cachedConnectionStrings[targetDatabase] = built;
            return built;
        }
        finally
        {
            _connectionStringLock.Release();
        }
    }

    public async Task<string> GetReadWriteConnectionStringAsync(string writableDatabase, CancellationToken cancellationToken)
    {
        return await BuildWriteStringAsync(_options.ResolveWritableDatabase(writableDatabase), cancellationToken);
    }

    private async Task<string> BuildWriteStringAsync(string targetDatabase, CancellationToken cancellationToken)
    {
        if (_cachedReadWriteConnectionStrings.TryGetValue(targetDatabase, out var cachedConnectionString))
        {
            return cachedConnectionString;
        }

        await _connectionStringLock.WaitAsync(cancellationToken);
        try
        {
            if (_cachedReadWriteConnectionStrings.TryGetValue(targetDatabase, out cachedConnectionString))
            {
                return cachedConnectionString;
            }

            var credential = _cachedCredential;
            if (credential is null)
            {
                credential = _credentialReader.ReadGenericCredential(_options.CredentialTarget);
                _cachedCredential = credential;
                CredentialReadCount++;
            }

            CachedUserName = credential.UserName;

            var builder = new SqlConnectionStringBuilder
            {
                DataSource = _options.Server,
                InitialCatalog = targetDatabase,
                UserID = credential.UserName,
                Password = credential.Password,
                ConnectTimeout = _options.Limits.ConnectTimeoutSeconds,
                Encrypt = _options.Connection.Encrypt,
                TrustServerCertificate = _options.Connection.TrustServerCertificate,
                ApplicationIntent = ApplicationIntent.ReadWrite,
                Pooling = true,
                ApplicationName = AppName(write: true)
            };

            var built = builder.ConnectionString;
            _cachedReadWriteConnectionStrings[targetDatabase] = built;
            return built;
        }
        finally
        {
            _connectionStringLock.Release();
        }
    }

    public void Reload()
    {
        _connectionStringLock.Wait();
        try
        {
            foreach (var value in _cachedConnectionStrings.Values.Concat(_cachedReadWriteConnectionStrings.Values))
            {
                using var connection = new SqlConnection(value);
                SqlConnection.ClearPool(connection);
            }

            _cachedConnectionStrings.Clear();
            _cachedReadWriteConnectionStrings.Clear();
            _cachedCredential = null;
            CachedUserName = null;
        }
        finally
        {
            _connectionStringLock.Release();
        }
    }

    private sealed class DatabaseScope(AsyncLocal<string?> ambient, string? priorDatabase) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ambient.Value = priorDatabase;
        }
    }
}
