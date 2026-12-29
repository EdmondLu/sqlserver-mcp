namespace SqlServerMcp.Core;

internal interface IVersionedModule
{
    int ObjectId { get; }
    DateTime ModifyDate { get; }
}

// Readers can refresh or reuse their own snapshot. Only its runtime owner can invalidate it.
internal interface IMetadataCache<TModule, TEdge> where TModule : IVersionedModule
{
    Task<TModule[]> GetModulesAsync(
        Func<CancellationToken, Task<TModule[]>> loadModules,
        Func<CancellationToken, Task<Dictionary<int, DateTime>>> loadVersions,
        CancellationToken cancellationToken);
    Task<TEdge[]> GetDependenciesAsync(Func<CancellationToken, Task<TEdge[]>> loadEdges,
        CancellationToken cancellationToken);
    TEdge[]? GetFreshDependencies();
}
