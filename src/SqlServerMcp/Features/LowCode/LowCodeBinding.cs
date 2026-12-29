using SqlServerMcp.Sql;

namespace SqlServerMcp.Features.LowCode;

// Transitional composition only. Bind after the target scope has been established.
internal static class LowCodeBinding
{
    extension(SqlMetadataService source)
    {
        internal LowCodeService LowCode =>
            new(source.LowCodeTarget, source.LowCodeReader, source.EnsureQueryResultBudget);
    }
}
