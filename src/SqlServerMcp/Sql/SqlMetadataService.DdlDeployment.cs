using System.Data.Common;
using SqlServerMcp.DataAccess;

namespace SqlServerMcp.Sql;

public sealed partial class SqlMetadataService
{
    internal DdlDeploymentSqlGuard DeploymentGuard => _deploymentGuard;

    async Task<DbConnection> IWriteConnections.OpenInspectionAsync(string database, CancellationToken token) =>
        await _connectionFactory.OpenConnectionAsync(database, token);

    async Task<DbConnection> IWriteConnections.OpenDeploymentAsync(string database, CancellationToken token) =>
        await _connectionFactory.OpenReadWriteConnectionAsync(database, token);
}
