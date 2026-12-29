using SqlServerMcp.Configuration;
using SqlServerMcp.Core;

namespace SqlServerMcp.Sql;

internal sealed record LowCodeTarget(string ConnectionName, string Database, SearchPaging Paging,
    TextSearchOptions TextSearch, ExecutionLimits Limits, DatabasePolicy Policy);

internal interface IConfigPatchVerifier
{
    Task<object> VerifyConfigPatchFileAsync(string filePath, string? profile, bool includeValues,
        CancellationToken cancellationToken);
}
