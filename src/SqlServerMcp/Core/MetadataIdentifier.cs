using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Core;

internal static class MetadataIdentifier
{
    internal static void Validate(string value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Contains('\0'))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, $"{parameter} must be one non-empty SQL identifier of at most 128 characters; supply schema and name separately.");
        }
    }

    internal static (string Database, string Schema, string Name) ResolveQualifiedObject(
        this CompiledTarget target, string? explicitDatabase,
        string? schema,
        string name,
        string defaultSchema = "dbo")
    {
        var (resolvedDb, resolvedSchema, resolvedName) = target.ResolveOptionalQualifiedObject(
            explicitDatabase,
            schema,
            name);
        return (
            resolvedDb,
            string.IsNullOrWhiteSpace(resolvedSchema) ? defaultSchema : resolvedSchema,
            resolvedName);
    }

    internal static (string Database, string? Schema, string Name) ResolveOptionalQualifiedObject(
        this CompiledTarget target, string? explicitDatabase,
        string? schema,
        string name)
    {
        string? dbFromQualifier = null;
        var effectiveSchema = string.IsNullOrWhiteSpace(schema) ? null : schema.Trim();
        var effectiveName = name?.Trim() ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(effectiveSchema))
        {
            var schemaParts = SplitMultipartIdentifier(effectiveSchema);
            if (schemaParts.Length == 1)
            {
                effectiveSchema = schemaParts[0];
            }
            else if (schemaParts.Length == 2)
            {
                if (string.IsNullOrWhiteSpace(schemaParts[0]) || string.IsNullOrWhiteSpace(schemaParts[1]))
                {
                    throw new SqlMcpException(
                        ErrorCodes.ConfigInvalid,
                        $"Malformed schema qualifier '{schema}'.",
                        schema);
                }

                dbFromQualifier = schemaParts[0];
                effectiveSchema = schemaParts[1];
            }
            else if (schemaParts.Length > 2)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    $"Schema qualifier '{schema}' may contain at most database.schema.",
                    schema);
            }
        }

        if (!string.IsNullOrWhiteSpace(effectiveName))
        {
            var nameParts = SplitMultipartIdentifier(effectiveName);
            if (nameParts.Length == 1)
            {
                effectiveName = nameParts[0];
            }
            else if (nameParts.Length == 2)
            {
                if (string.IsNullOrWhiteSpace(nameParts[0]) || string.IsNullOrWhiteSpace(nameParts[1]))
                {
                    throw new SqlMcpException(
                        ErrorCodes.ConfigInvalid,
                        $"Malformed object reference '{name}'.",
                        name);
                }

                ThrowIfExplicitSchemaConflicts(effectiveSchema, nameParts[0], name);
                effectiveSchema = nameParts[0];
                effectiveName = nameParts[1];
            }
            else if (nameParts.Length == 3)
            {
                if (string.IsNullOrWhiteSpace(nameParts[0]) || string.IsNullOrWhiteSpace(nameParts[2]))
                {
                    throw new SqlMcpException(
                        ErrorCodes.ConfigInvalid,
                        $"Malformed three-part object reference '{name}'.",
                        name);
                }

                if (!string.IsNullOrWhiteSpace(dbFromQualifier)
                    && !dbFromQualifier.Equals(nameParts[0], StringComparison.OrdinalIgnoreCase))
                {
                    throw new SqlMcpException(
                        ErrorCodes.ConfigInvalid,
                        $"Conflicting database qualifiers '{dbFromQualifier}' and '{nameParts[0]}'.",
                        name);
                }

                if (!string.IsNullOrWhiteSpace(nameParts[1]))
                {
                    ThrowIfExplicitSchemaConflicts(effectiveSchema, nameParts[1], name);
                    effectiveSchema = nameParts[1];
                }

                dbFromQualifier = nameParts[0];
                effectiveName = nameParts[2];
            }
            else if (nameParts.Length > 3)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    $"Object reference '{name}' exceeds three-part database.schema.object qualification.",
                    name,
                    "Linked-server or four-part object names are not supported.");
            }
        }

        if (!string.IsNullOrWhiteSpace(explicitDatabase)
            && !string.IsNullOrWhiteSpace(dbFromQualifier)
            && !NormalizeIdentifier(explicitDatabase).Equals(dbFromQualifier, StringComparison.OrdinalIgnoreCase))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                $"Conflicting database parameter '{explicitDatabase}' and object qualifier '{dbFromQualifier}'.",
                name);
        }

        var resolvedDatabase = target.RequireDatabase(dbFromQualifier ?? explicitDatabase);
        return (resolvedDatabase, effectiveSchema, effectiveName);
    }

    private static string[] SplitMultipartIdentifier(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return [];
        }

        var parts = new List<string>(3);
        var index = 0;
        while (true)
        {
            while (index < trimmed.Length && char.IsWhiteSpace(trimmed[index]))
            {
                index++;
            }

            if (index < trimmed.Length && trimmed[index] == '[')
            {
                index++;
                var sb = new System.Text.StringBuilder();
                var closed = false;
                while (index < trimmed.Length)
                {
                    if (trimmed[index] == ']')
                    {
                        if (index + 1 < trimmed.Length && trimmed[index + 1] == ']')
                        {
                            sb.Append(']');
                            index += 2;
                            continue;
                        }

                        index++;
                        closed = true;
                        break;
                    }

                    sb.Append(trimmed[index]);
                    index++;
                }

                if (!closed)
                {
                    throw new SqlMcpException(
                        ErrorCodes.ConfigInvalid,
                        $"Malformed bracketed identifier in '{value}'.",
                        value);
                }

                while (index < trimmed.Length && char.IsWhiteSpace(trimmed[index]))
                {
                    index++;
                }

                if (index < trimmed.Length && trimmed[index] != '.')
                {
                    throw new SqlMcpException(
                        ErrorCodes.ConfigInvalid,
                        $"Malformed bracketed identifier in '{value}'.",
                        value);
                }

                parts.Add(sb.ToString().Trim());
            }
            else
            {
                var start = index;
                while (index < trimmed.Length && trimmed[index] != '.')
                {
                    if (trimmed[index] == '[' || trimmed[index] == ']')
                    {
                        throw new SqlMcpException(
                            ErrorCodes.ConfigInvalid,
                            $"Malformed bracketed identifier in '{value}'.",
                            value);
                    }

                    index++;
                }

                parts.Add(trimmed[start..index].Trim());
            }

            if (index >= trimmed.Length)
            {
                break;
            }

            // Current character is '.'; consume and parse next segment (even if empty).
            index++;
        }

        return parts.ToArray();
    }

    internal static string NormalizeIdentifier(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']')
        {
            return trimmed[1..^1].Replace("]]", "]", StringComparison.Ordinal).Trim();
        }

        return trimmed;
    }

    private static void ThrowIfExplicitSchemaConflicts(string? effectiveSchema, string qualifiedSchema, string? rawName)
    {
        if (string.IsNullOrWhiteSpace(effectiveSchema))
        {
            return;
        }

        var unwrappedExplicit = NormalizeIdentifier(effectiveSchema);
        var unwrappedQualified = NormalizeIdentifier(qualifiedSchema);
        if (unwrappedExplicit.Equals("dbo", StringComparison.OrdinalIgnoreCase)
            || unwrappedExplicit.Equals(unwrappedQualified, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        throw new SqlMcpException(
            ErrorCodes.ConfigInvalid,
            $"Conflicting schema parameter '{effectiveSchema}' and object qualifier '{qualifiedSchema}'.",
            rawName,
            "Omit the schema parameter or pass the matching schema.");
    }
}
