using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Features;
using SqlServerMcp.Features.Batch;
using SqlServerMcp.Features.Catalog;
using SqlServerMcp.Features.LowCode;
using SqlServerMcp.Features.Metadata;
using SqlServerMcp.Features.Queries;
using SqlServerMcp.Features.QueryStore;
using SqlServerMcp.Features.Validation;
using SqlServerMcp.Features.Writes;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Runtime;

// Composition only. Individual features receive their readers and collaborators directly.
internal sealed class TargetServices
{
    internal TargetMetadataCache<UsageModuleSource, DependencyEdge> MetadataCache { get; } = new();
    internal SqlQueryReader Reader { get; }
    internal QueryContext Query { get; }
    internal ReadonlyQueryService Queries { get; }
    internal QueryStoreService QueryStore { get; }
    internal CatalogService Catalog { get; }
    internal DependencyService Dependencies { get; }
    internal ModuleDefinitionService Modules { get; }
    internal TableSchemaService Tables { get; }
    internal ILocalComparisonSource LocalComparison { get; }
    internal SqlErrorSuggestions Suggestions { get; }
    internal TextSearchHealth TextSearchHealth { get; }
    internal LowCodeService LowCode { get; }
    internal MetadataBatchService Batch { get; }
    internal ValidationReader ValidationReader { get; }
    internal ValidationService Validation { get; }
    internal ProcedureExecutor Procedures { get; }
    internal GuardedDataService GuardedData { get; }
    internal DeploymentService Deployment { get; }

    internal TargetServices(TargetSqlExecutor executor, TextSearchOptions textSearch, MeasureResponse measureResponse)
    {
        var target = executor.Target;
        // The same catalog may exist on several replicas. Bind both cursor formats to the route.
        var paging = new SearchPaging($"{target.ConnectionName}\n{target.Server}\n{target.Database}", JsonResponse.Options);
        Reader = new SqlQueryReader(executor, target.Limits.MaxCommandTimeoutSeconds);
        Query = new QueryContext(executor, paging, measureResponse);
        Queries = new ReadonlyQueryService(Query, Reader);
        QueryStore = new QueryStoreService(Query, Reader);

        var objects = new ObjectCatalogReader(Reader, target);
        var structure = new TableStructureReader(Reader, objects);
        var modules = new ModuleReader(Reader);
        var edges = new DependencyReader(Reader, MetadataCache);
        Dependencies = new DependencyService(target, paging, objects, edges, modules);
        Catalog = new CatalogService(target, paging, objects, new ColumnProfileReader(Reader, target),
            structure, modules, Dependencies);
        Modules = new ModuleDefinitionService(modules, target.Limits.MaxRows, Query.EnsureQueryResultBudget);
        Tables = new TableSchemaService(structure.ReadTableStructureAsync);
        LocalComparison = new LocalComparisonSource(target.Database, modules, new TableModelReader(Reader, objects));
        Suggestions = new SqlErrorSuggestions(Reader, target, objects);

        var lowCodeTarget = new LowCodeTarget(target.ConnectionName, target.Database, paging, textSearch,
            target.Limits, target.Policy);
        var lowCodeReader = new LowCodeReader(executor);
        TextSearchHealth = new TextSearchHealth(lowCodeTarget, lowCodeReader);
        LowCode = new LowCodeService(lowCodeTarget, lowCodeReader, Query.EnsureQueryResultBudget);
        Batch = new MetadataBatchService(target, paging, Catalog, Dependencies, Tables, structure, Modules,
            LocalComparison, LowCode);
        ValidationReader = new ValidationReader(Reader, target);
        Validation = new ValidationService(ValidationReader, LocalComparison, LowCode,
            ValidationReader.GetValidationTargetAsync, modules.ReadModuleAsync);

        Procedures = new ProcedureExecutor(target.Limits, Query.Results);
        GuardedData = new GuardedDataService(target, executor, Procedures.ExecuteProcedureRpcAsync,
            Query.EnsureQueryResultBudget);
        Deployment = new DeploymentService(target, executor, new DdlDeploymentSqlGuard(target), MetadataCache.Clear);
    }
}
