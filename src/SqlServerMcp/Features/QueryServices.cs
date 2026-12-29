using SqlServerMcp.Features.Queries;
using SqlServerMcp.Features.QueryStore;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Features;

// Keep the transitional binding on the feature side. The reader and the
// policy/cursor helpers always belong to the same leased target.
internal static class QueryServices
{
    extension(SqlMetadataService source)
    {
        internal ReadonlyQueryService Queries => new(source, source.Reader);
        internal QueryStoreService QueryStore => new(source, source.Reader);
    }
}
