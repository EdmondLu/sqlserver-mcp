using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Sql;
using SqlServerMcp.Tools;

namespace SqlServerMcp.Infrastructure;

// A backend represents one logical connection and one authorized catalog.
internal sealed class SqlBackend
{
    public SqlServerMcpOptions Options { get; }
    public SqlConnectionFactory Connections { get; }
    public SqlMetadataService Metadata { get; }

    public SqlBackend(SqlServerMcpOptions options, IWindowsCredentialReader credentials)
    {
        Options = options;
        Connections = new SqlConnectionFactory(options, credentials);
        Metadata = new SqlMetadataService(options, Connections, new ReadonlySqlGuard(options));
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
