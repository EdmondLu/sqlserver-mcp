using System.Data;

namespace SqlServerMcp.DataAccess;

internal sealed record UserSqlParameterSpec(
    string Name,
    object? Value,
    SqlDbType DbType,
    int? Size,
    string Definition);
