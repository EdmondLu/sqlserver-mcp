using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Tools;

namespace SqlServerMcp.Sql;

public sealed partial class SqlMetadataService
{
    private void PreflightDeploymentTargets(DeploymentTableInput[] tables, DeploymentModuleInput[] modules)
    {
        for (var i = 0; i < tables.Length; i++)
            Check($"tables[{i}]", tables[i]?.Schema, tables[i]?.Name);
        for (var i = 0; i < modules.Length; i++)
            Check($"modules[{i}]", modules[i]?.Schema, modules[i]?.Name);

        void Check(string path, string? schema, string? name)
        {
            try
            {
                _options.ResolveOptionalQualifiedObject(_connectionFactory.CurrentDatabase, schema, name ?? "");
            }
            catch (SqlMcpException error)
            {
                throw V4Config.Invalid($"{path}: {error.Message}");
            }
        }
    }
}
