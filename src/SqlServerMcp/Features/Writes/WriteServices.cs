using SqlServerMcp.Sql;

namespace SqlServerMcp.Features.Writes;

// Bind to the caller's target. No new credentials, pool, cache or request state.
internal static class WriteServices
{
    extension(SqlMetadataService source)
    {
        internal GuardedDataService GuardedData => new(source.Options, source.Executor,
            source.ExecuteProcedureRpcAsync, source.EnsureQueryResultBudget);

        internal DeploymentService Deployment => new(source.Options, source.Executor,
            source.DeploymentGuard, source.ClearMetadataCaches);
    }
}
