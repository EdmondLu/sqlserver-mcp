using SqlServerMcp.Core;

namespace SqlServerMcp.Runtime;

// The host supplies the wire encoder. Always use the target and format from the request's lease.
internal delegate long MeasureResponse(object result, IResponseContext options,
    string? login = null, long elapsedMs = 0);
