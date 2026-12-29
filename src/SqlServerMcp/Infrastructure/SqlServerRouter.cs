using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Runtime;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Infrastructure;

// A backend represents one logical connection and one authorized catalog.
internal sealed class SqlBackend
{
    public SqlServerMcpOptions Options { get; }
    public SqlConnectionFactory Connections { get; }
    private readonly Lazy<SqlMetadataService> _metadata;
    internal bool HasMetadata => _metadata.IsValueCreated;
    public SqlMetadataService Metadata => _metadata.Value;

    internal SqlBackend(CompiledTarget target, V4Config config, string path, IWindowsCredentialReader credentials,
        MeasureResponse measureResponse)
        : this(target.ToOptions(config, path), new TargetSqlExecutor(target.Endpoint, credentials), measureResponse) { }

    public SqlBackend(SqlServerMcpOptions options, IWindowsCredentialReader credentials, MeasureResponse measureResponse)
        : this(options, new SqlConnectionFactory(options, credentials), measureResponse) { }

    private SqlBackend(SqlServerMcpOptions options, TargetSqlExecutor executor, MeasureResponse measureResponse)
        : this(options, new SqlConnectionFactory(options, executor), measureResponse) { }

    private SqlBackend(SqlServerMcpOptions options, SqlConnectionFactory connections, MeasureResponse measureResponse)
    {
        Options = options;
        Connections = connections;
        _metadata = new(() => new SqlMetadataService(options, connections, new ReadonlySqlGuard(options), measureResponse));
    }

    internal void ClearMetadataCaches()
    {
        if (HasMetadata) Metadata.ClearMetadataCaches();
    }
}
