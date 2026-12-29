using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;
using ModuleDefinitionInfo = SqlServerMcp.Sql.SqlMetadataService.ModuleDefinitionInfo;

namespace SqlServerMcp.Features;

internal interface IModuleReader
{
    Task<ModuleDefinitionInfo> ReadModuleAsync(string schema, string name, CancellationToken cancellationToken);
}

internal interface IModuleComparisonSource : IModuleReader
{
    string ConnectionName { get; }
    string Server { get; }
    (string Database, string Schema, string Name) ResolveObject(string schema, string name);
    bool IsSameTarget(IModuleComparisonSource other);
    void EnsureResultBudget(object result);
}

internal interface ILocalComparisonSource : IModuleReader
{
    string Database { get; }
    Task<TableSchemaModel?> TryReadTableAsync(string schema, string name, CancellationToken cancellationToken);
}

internal static class ObjectReaders
{
    extension(SqlBackend target)
    {
        // Resolving both qualified names must not materialize either lazy metadata service.
        internal IModuleComparisonSource ModuleComparison => new ModuleComparisonSource(target);
    }

    extension(SqlMetadataService source)
    {
        internal ILocalComparisonSource LocalComparison => new MetadataReader(source);
        internal ModuleDefinitionService Modules =>
            new(new MetadataReader(source), source.ModuleMaxRows, source.EnsureQueryResultBudget);
        internal TableSchemaService Tables => new(source.ReadTableStructureAsync);
    }

    private sealed class ModuleComparisonSource(SqlBackend target) : IModuleComparisonSource
    {
        private SqlBackend Target { get; } = target;
        public string ConnectionName => Target.Options.ConnectionName;
        public string Server => Target.Options.Server;

        public (string Database, string Schema, string Name) ResolveObject(string schema, string name) =>
            Target.Options.ResolveQualifiedObject(Target.Options.Database, schema, name);

        public bool IsSameTarget(IModuleComparisonSource other) =>
            other is ModuleComparisonSource source && ReferenceEquals(Target, source.Target);

        public Task<ModuleDefinitionInfo> ReadModuleAsync(string schema, string name, CancellationToken cancellationToken) =>
            Target.Metadata.GetModuleDefinitionCoreAsync(schema, name, cancellationToken);

        public void EnsureResultBudget(object result) => Target.Metadata.EnsureQueryResultBudget(result);
    }

    private sealed class MetadataReader(SqlMetadataService source) : ILocalComparisonSource
    {
        public string Database => source.ComparisonDatabase;
        public Task<ModuleDefinitionInfo> ReadModuleAsync(string schema, string name, CancellationToken cancellationToken) =>
            source.GetModuleDefinitionCoreAsync(schema, name, cancellationToken);

        public Task<TableSchemaModel?> TryReadTableAsync(string schema, string name, CancellationToken cancellationToken) =>
            source.TryLoadTableSchemaModelAsync(schema, name, cancellationToken);
    }
}
