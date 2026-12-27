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
                var op = RequireBatchValue(item.Operation, "operation", null).Trim().ToLowerInvariant();
                ValidateBatchFields(item, op);
                if (op is "compare_module_to_file" or "compare_table_to_file" or "verify_config_patch_file")
                {
                    var path = RequireBatchValue(item.FilePath, "filePath", op);
                    if (!Path.IsPathFullyQualified(path) || path.Contains('\0'))
                        throw V4Config.Invalid("filePath must be an absolute path.");
                }

                if (op == "verify_config_patch_file")
                {
                    if (_options.Policy != null) ConnectionRegistry.RequireLowCode(_options.Policy);
                    continue;
                }
                if (op == "find_column")
                {
                    var column = RequireBatchValue(item.Column ?? item.Name, "column", op);
                    if (item.Name != null && item.Name != column)
                        throw V4Config.Invalid("Specify column or its name alias, not conflicting values.");
                    DecodeCursor(item.Cursor, FindColumnFingerprint(column, item.Exact ?? true));
                    continue;
                }

                var name = RequireBatchValue(item.Name, "name", op);
                var target = _options.ResolveOptionalQualifiedObject(_connectionFactory.CurrentDatabase, item.Schema, name);
                RequireBatchValue(target.Name, "name", op);
                switch (op)
                {
                    case "get_object_overview":
                    case "get_dependencies":
                        // GetObjectAsync binds both identifiers as nvarchar(128).
                        if (target.Name.Length > 128 || target.Name.Contains('\0') ||
                            target.Schema is { } schema && (schema.Length is 0 or > 128 || schema.Contains('\0')))
                            throw V4Config.Invalid("Object reference contains an invalid identifier.");
                        if (item.Direction != null && item.Direction.Trim().ToLowerInvariant() is not ("both" or "outgoing"))
                            throw V4Config.Invalid("direction must be both or outgoing.");
                        break;
                    case "resolve_object":
                        if (!IsSafeIdentifier(target.Schema ?? "dbo") || !IsSafeIdentifier(target.Name))
                            throw V4Config.Invalid("Object reference contains an invalid identifier.");
                        ObjectTypeMapper.MapAllTypes(item.ObjectTypes);
                        break;
                    case "describe_table":
                        BuildDescribeTablePreset(item.Mode);
                        break;
                    case "get_module_definition":
                        ValidateModuleSelection(item.Outline, item.Keyword, item.Keywords, item.StartLine, item.EndLine, item.Occurrence);
                        break;
                    case "compare_module_to_file":
                        BuildDiffOutputOptions(item.ContextLines, item.DiffMode, item.MaxHunks, item.MaxDiffLinesPerSide);
                        break;
                }
            }
            catch (SqlMcpException error)
            {
                throw new SqlMcpException(error.ErrorCode, $"requests[{i}]: {error.Message}",
                    error.Detail, error.Hint, errorDetails: new { index = i, stage = "preflight" });
            }
        }
    }

    // The shared request record is a union. Reject values that the selected operation would silently ignore.
    private static void ValidateBatchFields(MetadataBatchRequest item, string op)
    {
        var unused = op switch
        {
            "find_column" => item with { Column = null, Name = null, Limit = null, Cursor = null, Exact = null },
            "verify_config_patch_file" => item with { FilePath = null, Profile = null, IncludeValues = null },
            "get_indexes" => item with { Schema = null, Name = null },
            "get_dependencies" => item with { Schema = null, Name = null, Direction = null },
            "get_object_overview" => item with
            {
                Schema = null, Name = null, IncludeColumns = null, IncludeIndexes = null, IncludeDependencies = null
            },
            "resolve_object" => item with { Schema = null, Name = null, ObjectTypes = null, Limit = null },
            "describe_table" => item with
            {
                Schema = null, Name = null, Mode = null, Columns = null, ColumnPattern = null, IncludeIndexes = null,
                IncludeConstraints = null, IncludeForeignKeys = null, IncludeDefaults = null, IncludeDescriptions = null,
                IncludeTriggers = null
            },
            "get_module_definition" => item with
            {
                Schema = null, Name = null, Keyword = null, Keywords = null, StartLine = null, EndLine = null,
                ContextLines = null, BeforeLines = null, AfterLines = null, MaxMatches = null, Occurrence = null,
                CollapseOverlaps = null, IncludeLineNumbers = null, Outline = false
            },
            "compare_module_to_file" => item with
            {
                Schema = null, Name = null, FilePath = null, ContextLines = null, DiffMode = null,
                MaxHunks = null, MaxDiffLinesPerSide = null
            },
            "compare_table_to_file" => item with
            {
                Schema = null, Name = null, FilePath = null, IncludeDetails = null, IncludeDescriptions = null,
                MaxTotalTokens = null, Fields = null
            },
            _ => throw V4Config.Invalid("Unknown metadata operation.")
        };
        if (unused != new MetadataBatchRequest(item.Operation))
            throw V4Config.Invalid($"Unexpected field for batch operation '{op}'.");
    }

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
