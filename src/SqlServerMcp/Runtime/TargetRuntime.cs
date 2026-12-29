using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Extensions.LowCode;
using SqlServerMcp.Features;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Runtime;

// One executor and one lazy service graph per target per catalog generation.
// Resolving the two names for comparison must not materialize either set of services.
internal sealed class TargetRuntime : IModuleComparisonSource
{
    public CompiledTarget Options => Executor.Target;
    public TargetSqlExecutor Executor { get; }
    public TextSearchOptions TextSearch { get; }
    private readonly Lazy<TargetServices> _services;
    internal bool HasServices => _services.IsValueCreated;
    internal TargetServices Services => _services.Value;

    internal TargetRuntime(CompiledTarget target, IWindowsCredentialReader credentials, MeasureResponse measureResponse)
    {
        Executor = new TargetSqlExecutor(target, credentials);
        TextSearch = LowCodeCatalog.Build(target.Policy.Extensions);
        _services = new(() => new TargetServices(Executor, TextSearch, measureResponse));
    }

    internal void ClearMetadataCaches()
    {
        if (HasServices) Services.MetadataCache.Clear();
    }

    string IModuleComparisonSource.ConnectionName => Options.ConnectionName;
    string IModuleComparisonSource.Server => Options.Server;
    (string Database, string Schema, string Name) IModuleComparisonSource.ResolveObject(string schema, string name) =>
        Options.ResolveQualifiedObject(Options.Database, schema, name);

    public bool IsSameTarget(IModuleComparisonSource other) => ReferenceEquals(this, other);

    Task<ModuleDefinitionInfo> IModuleReader.ReadModuleAsync(string schema, string name, CancellationToken cancellationToken) =>
        Services.LocalComparison.ReadModuleAsync(schema, name, cancellationToken);

    void IModuleComparisonSource.EnsureResultBudget(object result) => Services.Query.EnsureQueryResultBudget(result);
}
