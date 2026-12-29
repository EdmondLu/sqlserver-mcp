using System.Data;

namespace SqlServerMcp.Core;

internal readonly record struct ProcedureInput(
    string Name, SqlDbType Type, object? Value, int? Size = null, byte? Precision = null, byte? Scale = null)
{
    internal const string ReturnCodeName = "@__returnCode";
}
