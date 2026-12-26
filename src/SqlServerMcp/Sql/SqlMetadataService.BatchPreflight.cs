using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Tools;

namespace SqlServerMcp.Sql;

public sealed partial class SqlMetadataService
{
    // Do not create any tasks until every target is validated. Lookups themselves
    // (e.g. missing objects or unreadable files) still return per-item outcomes.
    private void PreflightBatch(MetadataBatchRequest[] requests)
    {
        for (var i = 0; i < requests.Length; i++)
        {
            try
            {
                var item = requests[i] ?? throw V4Config.Invalid("Expected an object.");
                var op = item.Operation?.Trim().ToLowerInvariant();
                switch (op)
                {
                    case "verify_config_patch_file":
                        if (_options.Policy != null) ConnectionRegistry.RequireLowCode(_options.Policy);
                        RequireBatchValue(item.FilePath, "filePath", op);
                        break;
                    case "find_column":
                        RequireBatchValue(item.Column ?? item.Name, "column", op);
                        break;
                    case "compare_module_to_file":
                    case "compare_table_to_file":
                        RequireBatchValue(item.FilePath, "filePath", op);
                        goto case "resolve_object";
                    case "resolve_object":
                    case "describe_table":
                    case "get_indexes":
                    case "get_module_definition":
                        var name = RequireBatchValue(item.Name, "name", op);
                        _options.ResolveOptionalQualifiedObject(_connectionFactory.CurrentDatabase, item.Schema, name);
                        break;
                    default:
                        throw V4Config.Invalid("Unknown metadata operation.");
                }
            }
            catch (SqlMcpException error)
            {
                throw new SqlMcpException(error.ErrorCode, $"requests[{i}]: {error.Message}",
                    error.Detail, error.Hint, errorDetails: new { index = i, stage = "preflight" });
            }
        }
    }
}
