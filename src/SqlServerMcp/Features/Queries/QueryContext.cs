using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Features.Queries;

// SQL execution and response measurement must use the same immutable target for the entire call.
internal sealed class QueryContext(TargetSqlExecutor executor, SearchPaging paging, MeasureResponse measureResponse)
{
    internal CompiledTarget Options => executor.Target;
    internal ReadonlySqlGuard QueryGuard { get; } = new(executor.Target);
    internal ResultSetReader Results { get; } = new(executor.Target.Limits);
    internal SearchPaging Paging { get; } = paging;
    internal MeasureResponse MeasureResponse { get; } = measureResponse;
    internal string? QueryLogin => executor.CachedUserName;

    internal int ResolveCommandTimeoutSeconds(int? requested)
    {
        var limits = Options.Limits;
        if (requested < 1 || requested > limits.MaxCommandTimeoutSeconds)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid,
                $"timeoutSeconds must be between 1 and {limits.MaxCommandTimeoutSeconds}.",
                hint: "Omit timeoutSeconds to use the configured command timeout.");
        }

        return requested ?? limits.CommandTimeoutSeconds;
    }

    internal void EnsureQueryResultBudget(object result, string? hint = null)
    {
        // Reserve room for the final elapsed-time/timestamp context, which is added after this check.
        var measured = MeasureResponse(result, Options, QueryLogin);
        new Core.ResponseBudget(Options.Limits.MaxResultMb).EnsureFits(measured, reserveBytes: 256, hint: hint);
    }
}
