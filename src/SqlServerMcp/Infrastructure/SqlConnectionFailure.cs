using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json.Serialization;

namespace SqlServerMcp.Infrastructure;

// Only classify failures raised while opening a connection. The same driver
// number (notably -2) during command execution has a different recovery path.
internal sealed record SqlConnectionFailure(
    string Reason, [property: JsonIgnore] string Message, [property: JsonIgnore] string Advice)
{
    public string Stage => "connection_open";

    internal const string Stop = "Stop retrying. 连接失败时停止重试。";
    internal const string UnknownAdvice = "请核对连接目标并查看驱动或服务端诊断，当前信息不足以判断原因。";

    internal static SqlMcpException Create(IEnumerable<int> errors, Exception? cause = null)
    {
        var numbers = errors.Select(n => (int?)n).ToArray();
        // SQL Server can report 4060 together with the generic login rejection 18456.
        var number = numbers.FirstOrDefault(n => n is 4060 or 4064 or 916)
            ?? numbers.FirstOrDefault(n => n is 18470 or 18487 or 18488)
            ?? numbers.FirstOrDefault(n => n is 18456 or 18452)
            ?? numbers.FirstOrDefault();
        var failure = Describe(number, cause);
        return new SqlMcpException(ErrorCodes.SqlConnectionFailed, failure.Message,
            hint: Stop + failure.Advice, innerException: cause, sqlErrorNumber: number,
            suggestions: [failure.Advice], errorDetails: failure);
    }

    private static SqlConnectionFailure Describe(int? number, Exception? cause) => number switch
    {
        4060 or 4064 or 916 => new("database_unavailable", "SQL Server could not open the database.",
            "请核对目标库或默认库名称、数据库状态和该登录的访问权限。"),
        18470 => new("login_rejected", "The SQL Server login is disabled.",
            "登录账号已被禁用，请联系管理员核对账号状态。"),
        18487 or 18488 => new("login_rejected", "SQL Server requires a password change.",
            "密码已过期或必须更改。请通过正式渠道更新密码，再更新本地凭据。"),
        18452 or 18456 => new("login_rejected", "SQL Server rejected the login.",
            "服务器已拒绝登录。请核对实例、绑定的凭据、账号状态和认证方式。具体原因请管理员查看 SQL Server 登录失败日志。"),
        // SqlClient can expose native WAIT_TIMEOUT (258) even on macOS.
        -2 or 258 or 10060 => Timeout(),
        _ when cause is AuthenticationException || cause?.InnerException is AuthenticationException =>
            new("tls", "SQL Server TLS negotiation failed.",
            "请核对服务器证书、主机名、证书信任链和加密设置。"),
        53 or 10051 or 10061 or 10065 or 11001 or 11004 => Network(),
        _ when cause?.GetBaseException() is SocketException socket =>
            socket.SocketErrorCode == SocketError.TimedOut ? Timeout() : Network(),
        _ => new("unknown", "Failed to connect to SQL Server.", UnknownAdvice)
    };

    private static SqlConnectionFailure Timeout() => new("connect_timeout", "The SQL Server connection timed out.",
        "建立连接超时。请检查目标地址、端口、网络连通性和服务响应。");

    private static SqlConnectionFailure Network() => new("network", "The SQL Server network connection failed.",
        "请检查主机名、端口和 SQL Server 服务。目标仅在内网可见时，再核对内网/VPN 连接。");
}
