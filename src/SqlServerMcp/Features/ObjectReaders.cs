using SqlServerMcp.Features.Metadata;
using SqlServerMcp.Sql;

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

internal sealed class LocalComparisonSource(string database, IModuleReader modules, TableModelReader tables)
    : ILocalComparisonSource
{
    public string Database => database;

    public Task<ModuleDefinitionInfo> ReadModuleAsync(string schema, string name, CancellationToken cancellationToken) =>
        modules.ReadModuleAsync(schema, name, cancellationToken);

    public Task<TableSchemaModel?> TryReadTableAsync(string schema, string name, CancellationToken cancellationToken) =>
        tables.TryLoadTableSchemaModelAsync(schema, name, cancellationToken);
}
