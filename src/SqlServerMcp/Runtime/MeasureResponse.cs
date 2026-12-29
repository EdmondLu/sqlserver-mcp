using SqlServerMcp.Configuration;

namespace SqlServerMcp.Runtime;

// The host supplies the wire encoder. Always use the target and format from the request's lease.
public delegate long MeasureResponse(object result, SqlServerMcpOptions options,
    string? login = null, long elapsedMs = 0, string? database = null);
