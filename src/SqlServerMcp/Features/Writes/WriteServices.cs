using SqlServerMcp.Sql;

namespace SqlServerMcp.Features.Writes;

// Bind to the caller's target. No new credentials, pool, cache or request state.
internal static class WriteServices
{
    extension(SqlMetadataService source)
    {
        internal GuardedDataService GuardedData => new(source.WriteOptions, source,
            source.ExecuteProcedureRpcAsync, source.EnsureQueryResultBudget);

        internal DeploymentService Deployment => new(source.WriteOptions, source,
            source.DeploymentGuard, source.ClearDatabaseMetadataCaches);
    }
}
