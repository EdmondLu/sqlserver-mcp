using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Extensions.LowCode;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Runtime;

// One resource owner per logical target. Probing and discovery do not instantiate the metadata service.
internal sealed class SqlBackend
{
    public CompiledTarget Options => Executor.Target;
    public TargetSqlExecutor Executor { get; }
    public TextSearchOptions TextSearch { get; }
    private readonly Lazy<SqlMetadataService> _metadata;
    internal bool HasMetadata => _metadata.IsValueCreated;
    public SqlMetadataService Metadata => _metadata.Value;

    internal SqlBackend(CompiledTarget target, IWindowsCredentialReader credentials, MeasureResponse measureResponse)
    {
        Executor = new TargetSqlExecutor(target, credentials);
        TextSearch = LowCodeCatalog.Build(target.Policy.Extensions);
        _metadata = new(() => new SqlMetadataService(Executor, TextSearch, measureResponse));
    }

    internal void ClearMetadataCaches()
    {
        if (HasMetadata) Metadata.ClearMetadataCaches();
    }
}
