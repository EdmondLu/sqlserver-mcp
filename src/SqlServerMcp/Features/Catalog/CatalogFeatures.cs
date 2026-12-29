using SqlServerMcp.Features.Batch;
using SqlServerMcp.Features.LowCode;
using SqlServerMcp.Features.Catalog;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Features;

internal static class CatalogFeatures
{
    extension(SqlMetadataService source)
    {
        internal CatalogService Catalog => new(source);
        internal DependencyService Dependencies => new(source);
        internal MetadataBatchService Batch => new(source, source.LowCode);
    }
}
