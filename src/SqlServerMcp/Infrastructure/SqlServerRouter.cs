using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Sql;
using SqlServerMcp.Tools;

namespace SqlServerMcp.Infrastructure;

// A backend represents one logical connection and one authorized catalog.
internal sealed class SqlBackend
{
    public SqlServerMcpOptions Options { get; }
    public SqlConnectionFactory Connections { get; }
    private readonly Lazy<SqlMetadataService> _metadata;
    internal bool HasMetadata => _metadata.IsValueCreated;
    public SqlMetadataService Metadata => _metadata.Value;

    internal SqlBackend(CompiledTarget target, V4Config config, string path, IWindowsCredentialReader credentials)
        : this(target.ToOptions(config, path), new TargetSqlExecutor(target.Endpoint, credentials)) { }

    public SqlBackend(SqlServerMcpOptions options, IWindowsCredentialReader credentials)
        : this(options, new SqlConnectionFactory(options, credentials)) { }

    private SqlBackend(SqlServerMcpOptions options, TargetSqlExecutor executor)
        : this(options, new SqlConnectionFactory(options, executor)) { }

    private SqlBackend(SqlServerMcpOptions options, SqlConnectionFactory connections)
    {
        Options = options;
        Connections = connections;
        _metadata = new(() => new SqlMetadataService(options, connections, new ReadonlySqlGuard(options)));
    }

    internal void ClearMetadataCaches()
    {
        if (HasMetadata) Metadata.ClearMetadataCaches();
    }
}

// Scoped by the MCP SDK. Fail closed if a call ever bypasses the routing filter.
internal sealed class SqlRequestRoute
{
    internal RuntimeCatalog.RequestLease? Lease { get; set; }
    internal ConnectionRegistry? Registry => Lease?.Registry;
    private SqlServerToolService? _service;
    public SqlServerToolService Service => _service ?? throw new InvalidOperationException("Missing SQL request route.");

    public void Bind(SqlBackend target, SqlBackend? comparison, ILogger logger)
    {
        if (_service is not null)
        {
            throw new InvalidOperationException("SQL request route is already bound.");
        }

        _service = new SqlServerToolService(target.Options, target.Connections, target.Metadata, logger)
        {
            ComparisonSource = comparison?.Metadata
        };
    }
}
