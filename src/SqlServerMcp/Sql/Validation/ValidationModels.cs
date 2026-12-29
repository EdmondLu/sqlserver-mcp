
namespace SqlServerMcp.Sql;

internal sealed record ValidationObject(
    string Schema,
    string Name,
    string Type,
    IReadOnlySet<string> Columns);

internal sealed record ValidationTarget(
    string Schema,
    string Name,
    string Type,
    bool Exists,
    ValidationParameter[] Parameters);

internal sealed record ValidationParameter(string Name, string DataType);
