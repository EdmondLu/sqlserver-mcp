using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;

namespace SqlServerMcp.Infrastructure;

// Compatibility for existing feature methods. Runtime targets and the new probe share
// the exact same executor, credential state and pair of connection strings.
public sealed class SqlConnectionFactory
{
    internal const string ConnectionFailedHint = SqlConnectionFailure.Stop + SqlConnectionFailure.UnknownAdvice;
    private readonly SqlServerMcpOptions _options;
    private readonly LegacyCatalogs? _legacy;
    internal TargetSqlExecutor Executor { get; }

    internal SqlConnectionFactory(SqlServerMcpOptions options, TargetSqlExecutor executor)
    {
        _options = options;
        Executor = executor;
    }

    public SqlConnectionFactory(SqlServerMcpOptions options, IWindowsCredentialReader credentialReader)
    {
        _options = options;
        var databases = options.GetEffectiveAllowedDatabases();
        if (options.Policy is null && databases.Length > 1)
        {
            // Only standalone, pre-V4 method bindings use more than one catalog.
            var shared = new SharedCredentialCache(credentialReader);
            _legacy = new LegacyCatalogs(shared, databases.ToDictionary(db => db,
                db => Create(db, shared), StringComparer.OrdinalIgnoreCase));
            Executor = _legacy.Targets[options.ResolveAllowedDatabase(null)];
        }
        else Executor = Create(SqlServerMcpOptions.NormalizeIdentifier(options.Database), credentialReader);

        TargetSqlExecutor Create(string db, IWindowsCredentialReader reader) =>
            new(SqlEndpoint.Create(new TargetId(options.Policy is null ? "" : options.ConnectionName, db),
                options.Server, options.CredentialTarget, options.Connection, options.Limits), reader);
    }

    private sealed record LegacyCatalogs(SharedCredentialCache Credentials, Dictionary<string, TargetSqlExecutor> Targets)
    {
        internal AsyncLocal<string?> Current { get; } = new();
    }

    public int CredentialReadCount => _legacy?.Credentials.ReadCount ?? Executor.CredentialReadCount;
    public string? CachedUserName => Executor.CachedUserName
        ?? _legacy?.Targets.Values.FirstOrDefault(t => t.CachedUserName is not null)?.CachedUserName;
    public string CurrentDatabase => _legacy?.Current.Value ?? Executor.Endpoint.Id.Database;

    private TargetSqlExecutor Resolve(string? database)
    {
        var db = _options.ResolveAllowedDatabase(database, CurrentDatabase);
        if (_legacy is not null) return _legacy.Targets[db];
        if (db != Executor.Endpoint.Id.Database)
            throw V4Config.Invalid("The database does not match the bound target.");
        return Executor;
    }

    public IDisposable UseDatabase(string? database)
    {
        var target = Resolve(database);
        if (_legacy is null) return FixedScope.Instance;
        var prior = _legacy.Current.Value;
        _legacy.Current.Value = target.Endpoint.Id.Database;
        return new DatabaseScope(_legacy.Current, prior);
    }

    public Task<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken) =>
        OpenConnectionAsync(CurrentDatabase, cancellationToken);

    public async Task<SqlConnection> OpenConnectionAsync(string? database, CancellationToken cancellationToken) =>
        await Resolve(database).OpenAsync(false, cancellationToken);

    internal async Task<SqlConnection> OpenDataConnectionAsync(SqlPermission required, CancellationToken cancellationToken)
    {
        if (_options.Policy is not { } policy || (required & DatabasePolicy.DataMask) == 0 ||
            (required & ~(DatabasePolicy.DataMask | SqlPermission.Select)) != 0 || !policy.Has(required) ||
            CurrentDatabase != _options.Database)
            throw new SqlMcpException(ErrorCodes.SqlGuardRejected, "Data operation is not allowed by this profile.");
        return await Executor.OpenAsync(true, cancellationToken);
    }

    public async Task<SqlConnection> OpenReadWriteConnectionAsync(string writableDatabase, CancellationToken cancellationToken) =>
        await Resolve(_options.ResolveWritableDatabase(writableDatabase)).OpenAsync(true, cancellationToken);

    public Task<string> GetConnectionStringAsync(CancellationToken cancellationToken) =>
        GetConnectionStringAsync(CurrentDatabase, cancellationToken);

    public async Task<string> GetConnectionStringAsync(string? database, CancellationToken cancellationToken) =>
        await Resolve(database).ConnectionStringAsync(false, cancellationToken);

    public async Task<string> GetReadWriteConnectionStringAsync(string writableDatabase, CancellationToken cancellationToken) =>
        await Resolve(_options.ResolveWritableDatabase(writableDatabase)).ConnectionStringAsync(true, cancellationToken);

    public void Reload()
    {
        if (_legacy is null) Executor.Reload();
        else
        {
            _legacy.Credentials.Invalidate(_options.CredentialTarget);
            foreach (var target in _legacy.Targets.Values) target.Reload();
        }
    }

    private sealed class FixedScope : IDisposable
    {
        internal static readonly FixedScope Instance = new();
        public void Dispose() { }
    }

    private sealed class DatabaseScope(AsyncLocal<string?> ambient, string? priorDatabase) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ambient.Value = priorDatabase;
        }
    }
}
