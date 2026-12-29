using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Features.Diagnostics;

internal sealed record ConnectionIdentity(string DatabaseName, string LoginName, string UserName, string ServerName);

internal static class ConnectionProbeService
{
    private const string Query = """
        SELECT
            database_name=DB_NAME(),
            login_name=SUSER_SNAME(),
            user_name=USER_NAME(),
            server_name=@@SERVERNAME;
        """;

    // The caller owns the lifetime, either a runtime lease or a one-shot management probe.
    internal static async Task<ConnectionIdentity> ProbeAsync(ISingleRowQuery executor, CancellationToken cancellationToken)
    {
        var identity = await executor.ReadFirstAsync(Query, row =>
            new ConnectionIdentity(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3)),
            cancellationToken);
        return identity ?? throw new SqlMcpException(
            ErrorCodes.SqlConnectionFailed, "Connection test returned no rows.",
            hint: SqlConnectionFailure.Stop + "连接已建立，但测试查询未返回结果。请核对目标库和会话状态。");
    }
}
