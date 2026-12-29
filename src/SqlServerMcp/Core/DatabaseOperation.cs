using SqlServerMcp.Configuration;

namespace SqlServerMcp.Core;

// A diagnostic still requires an exact configured target, even without a SQL permission bit.
internal sealed record DatabaseOperation(string Name, SqlPermission Required)
{
    internal static readonly DatabaseOperation TestConnection = new("test_connection", SqlPermission.None);
}
