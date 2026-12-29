using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Mcp;

namespace SqlServerMcp.Infrastructure;

public static class McpToolCallFilter
{
    public static IMcpServerBuilder ConfigureToolCallFilter(this IMcpServerBuilder builder)
    {
        return builder.WithRequestFilters(filters => filters.AddCallToolFilter(Apply));
    }

    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Apply(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next)
    {
        return async (context, cancellationToken) =>
        {
            if (context.MatchedPrimitive is not McpServerTool tool)
            {
                return await next(context, cancellationToken);
            }

            var stopwatch = Stopwatch.StartNew();
            var router = context.Services?.GetService<RuntimeCatalog>();
            var options = router?.Current.Offline.Options ?? context.Services?.GetService<SqlServerMcpOptions>();
            var connectionFactory = context.Services?.GetService<SqlConnectionFactory>();
            var logger = context.Services?.GetService<ILogger>();
            var toolName = context.Params?.Name ?? tool.ProtocolTool.Name;
            var arguments = context.Params?.Arguments;

            try
            {
                using var lease = router?.Acquire(discovery: toolName == "list_connections");
                if (lease != null)
                {
                    // Invalid arguments cannot give an offline tool a database context.
                    var hasTarget = tool.ProtocolTool.InputSchema.TryGetProperty("properties", out var fields)
                        && fields.TryGetProperty("database", out _) && fields.TryGetProperty("connection", out _);
                    options = lease.Registry.ResponseOptionsFor(hasTarget ? arguments : null);
                }

                var validation = ValidateAndSanitizeArguments(toolName, tool.ProtocolTool.InputSchema, arguments);
                if (validation.Failure is not null)
                {
                    stopwatch.Stop();
                    LogFilterError(logger, toolName, validation.Failure.ErrorCode, validation.Failure.Message);
                    return CreateErrorResult(
                        toolName,
                        validation.Failure.ErrorCode,
                        validation.Failure.Message,
                        validation.Failure.Detail,
                        validation.Failure.Hint,
                        validation.Failure.ErrorDetails,
                        options,
                        connectionFactory,
                        arguments,
                        stopwatch.ElapsedMilliseconds);
                }

                if (validation.SanitizedArguments is not null && context.Params is not null)
                {
                    context.Params.Arguments = validation.SanitizedArguments;
                }

                if (lease is not null)
                {
                    if (toolName != tool.ProtocolTool.Name)
                        throw V4Config.Invalid("The selected tool and requested operation differ.");
                    var snapshot = lease.Registry;
                    var inputs = context.Params?.Arguments;
                    var (target, comparison) = snapshot.Authorize(toolName, inputs);
                    options = target.Options;
                    connectionFactory = target.Connections;
                    var services = context.Services!;
                    var targetLogger = services.GetRequiredService<ILogger>()
                        .ForContext("connection", options.ConnectionName);
                    if (tool.Metadata.OfType<DatabaseOperation>().SingleOrDefault() is { } operation)
                    {
                        if (operation.Name != toolName || !target.Options.Policy!.Has(operation.Required))
                            throw V4Config.Invalid("The database operation does not match the request.");
                        return await DatabaseTools.RunBoundAsync(context, operation, target, targetLogger, next, cancellationToken);
                    }
                    var route = services.GetRequiredService<SqlRequestRoute>();
                    route.Lease = lease;
                    route.Bind(target, comparison, targetLogger);
                    try
                    {
                        return await next(context, cancellationToken);
                    }
                    finally
                    {
                        // A procedure can commit before throwing. A deployment can
                        // commit before post-deployment verification fails.
                        if (toolName == "execute_procedure" ||
                            (toolName == "deploy_tsql_script" && inputs!.TryGetValue("dryRun", out var preview)
                                && preview.ValueKind == JsonValueKind.False))
                        {
                            snapshot.InvalidateMetadata(target);
                            var current = router!.Current;
                            if (!ReferenceEquals(current, snapshot)) current.InvalidateMetadata(target);
                        }
                    }
                }

                return await next(context, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (McpProtocolException)
            {
                throw;
            }
            catch (SqlMcpException ex)
            {
                stopwatch.Stop();
                LogFilterError(logger, toolName, ex.ErrorCode, ex.Message);
                return CreateErrorResult(
                    toolName,
                    ex.ErrorCode,
                    ex.Message,
                    ex.Detail,
                    ex.Hint ?? (ex.ErrorCode == ErrorCodes.SqlConnectionFailed ? SqlConnectionFactory.ConnectionFailedHint : null),
                    ex.ErrorDetails,
                    options,
                    connectionFactory,
                    context.Params?.Arguments,
                    stopwatch.ElapsedMilliseconds,
                    ex.SqlErrorNumber,
                    ex.LineNumber,
                    ex.Suggestions);
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                var unwrapped = UnwrapException(ex);
                var isBindingError = unwrapped is JsonException or ArgumentException or FormatException or InvalidCastException;
                var errorCode = isBindingError ? ErrorCodes.ConfigInvalid : ErrorCodes.UnknownError;
                var message = isBindingError
                    ? $"Invalid arguments for tool '{toolName}'."
                    : $"Unexpected error invoking tool '{toolName}'.";
                var allowedParams = GetAllowedParameterNames(tool.ProtocolTool.InputSchema, tool.ProtocolTool.InputSchema);
                var hint = allowedParams.Length > 0
                    ? $"Verify argument names and JSON value types for '{toolName}'. Allowed parameters: {string.Join(", ", allowedParams)}."
                    : $"Tool '{toolName}' accepts no parameters.";

                LogFilterError(logger, toolName, errorCode, unwrapped.Message);
                return CreateErrorResult(
                    toolName,
                    errorCode,
                    message,
                    unwrapped.Message,
                    hint,
                    new
                    {
                        stage = isBindingError ? "argument_binding" : "tool_invocation",
                        exceptionType = unwrapped.GetType().Name,
                        allowedParameters = allowedParams
                    },
                    options,
                    connectionFactory,
                    context.Params?.Arguments,
                    stopwatch.ElapsedMilliseconds);
            }
        };
    }

    private static ValidationOutcome ValidateAndSanitizeArguments(
        string toolName,
        JsonElement rootSchema,
        IDictionary<string, JsonElement>? arguments)
    {
        var resolvedRoot = ResolveSchemaNode(rootSchema, rootSchema);
        if (resolvedRoot.ValueKind != JsonValueKind.Object)
        {
            return ValidationOutcome.Success(null);
        }

        var missingPaths = new List<string>();
        var unknownPaths = new List<string>();
        var unknownDetails = new List<string>();
        Dictionary<string, JsonElement>? sanitized = null;
        var changed = false;

        ValidateTopLevelObject(
            resolvedRoot,
            rootSchema,
            arguments,
            missingPaths,
            unknownPaths,
            unknownDetails,
            out sanitized,
            out changed);

        if (missingPaths.Count > 0 || unknownPaths.Count > 0)
        {
            var allowed = GetAllowedParameterNames(resolvedRoot, rootSchema);
            var detailParts = new List<string>();
            if (missingPaths.Count > 0)
            {
                detailParts.Add($"Missing required parameter(s): {string.Join(", ", missingPaths)}.");
            }

            if (unknownDetails.Count > 0)
            {
                detailParts.Add($"Unknown parameter(s): {string.Join(", ", unknownDetails)}.");
            }

            var message = (missingPaths.Count, unknownPaths.Count) switch
            {
                ( > 0, > 0) => $"Invalid arguments for tool '{toolName}': missing required parameter(s) and unknown parameter(s).",
                ( > 0, 0) => $"Missing required parameter(s) for tool '{toolName}': {string.Join(", ", missingPaths)}.",
                _ => $"Unknown parameter(s) for tool '{toolName}': {string.Join(", ", unknownPaths)}."
            };

            var hint = allowed.Length > 0
                ? $"Pass only declared parameter names for '{toolName}'. Allowed parameters: {string.Join(", ", allowed)}."
                : $"Tool '{toolName}' takes no parameters; pass an empty arguments object {{}}.";

            var requiredTopLevel = GetRequiredNames(resolvedRoot).ToArray();
            return ValidationOutcome.Fail(new ValidationFailure(
                ErrorCodes.ConfigInvalid,
                message,
                string.Join(" ", detailParts),
                unknownPaths.Any(p => p.StartsWith("requests[", StringComparison.Ordinal) && p.EndsWith(".database", StringComparison.Ordinal))
                    ? "Move database to the top level. Split requests by database." : hint,
                new
                {
                    stage = "argument_validation",
                    missingParameters = missingPaths.ToArray(),
                    unknownParameters = unknownPaths.ToArray(),
                    requiredParameters = requiredTopLevel,
                    allowedParameters = allowed
                }));
        }

        return ValidationOutcome.Success(changed ? sanitized : null);
    }

    private static void ValidateTopLevelObject(
        JsonElement objectSchema,
        JsonElement rootSchema,
        IDictionary<string, JsonElement>? arguments,
        List<string> missingPaths,
        List<string> unknownPaths,
        List<string> unknownDetails,
        out Dictionary<string, JsonElement>? sanitized,
        out bool changed)
    {
        sanitized = null;
        changed = false;

        if (!TryReadObjectProperties(objectSchema, rootSchema, out var propertySchemas, out var caseInsensitiveProperties))
        {
            return;
        }

        var requiredNames = GetRequiredNames(objectSchema);
        var requiredSet = new HashSet<string>(requiredNames, StringComparer.Ordinal);

        if (arguments is { Count: > 0 })
        {
            foreach (var kvp in arguments)
            {
                if (!propertySchemas.TryGetValue(kvp.Key, out var propSchema))
                {
                    unknownPaths.Add(kvp.Key);
                    unknownDetails.Add(FormatUnknownField(kvp.Key, caseInsensitiveProperties));
                    continue;
                }

                if (!requiredSet.Contains(kvp.Key) && kvp.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                {
                    changed = true;
                    continue;
                }

                var childSanitized = ValidateAndSanitizeValue(
                    kvp.Key,
                    propSchema,
                    rootSchema,
                    kvp.Value,
                    missingPaths,
                    unknownPaths,
                    unknownDetails,
                    out var childChanged);
                if (childChanged)
                {
                    changed = true;
                }

                if (changed && sanitized is null)
                {
                    sanitized = CopyPriorSanitizedKeys(arguments, kvp.Key, requiredSet, propertySchemas);
                }

                if (sanitized is not null)
                {
                    sanitized[kvp.Key] = childChanged ? childSanitized : kvp.Value;
                }
            }
        }

        foreach (var reqName in requiredNames)
        {
            if (arguments is null
                || !arguments.TryGetValue(reqName, out var value)
                || value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                missingPaths.Add(reqName);
            }
        }

        if (changed && sanitized is null && arguments is not null)
        {
            sanitized = CopyPriorSanitizedKeys(arguments, stopKey: null, requiredSet, propertySchemas);
        }
    }

    private static Dictionary<string, JsonElement> CopyPriorSanitizedKeys(
        IDictionary<string, JsonElement> arguments,
        string? stopKey,
        HashSet<string> requiredSet,
        Dictionary<string, JsonElement> propertySchemas)
    {
        var copy = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var kvp in arguments)
        {
            if (stopKey is not null && string.Equals(kvp.Key, stopKey, StringComparison.Ordinal))
            {
                break;
            }

            if (!propertySchemas.ContainsKey(kvp.Key))
            {
                continue;
            }

            if (!requiredSet.Contains(kvp.Key) && kvp.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                continue;
            }

            copy[kvp.Key] = kvp.Value;
        }

        return copy;
    }

    private static JsonElement ValidateAndSanitizeValue(
        string path,
        JsonElement schema,
        JsonElement rootSchema,
        JsonElement value,
        List<string> missingPaths,
        List<string> unknownPaths,
        List<string> unknownDetails,
        out bool changed)
    {
        changed = false;
        var resolvedSchema = ResolveSchemaNode(schema, rootSchema);

        if (value.ValueKind == JsonValueKind.Object)
        {
            if (!TryReadObjectProperties(resolvedSchema, rootSchema, out var propSchemas, out var caseInsensitive))
            {
                // Free-form object/dictionary schema without declared properties (e.g., parameters/templateValues).
                return value;
            }

            var requiredNames = GetRequiredNames(resolvedSchema);
            var requiredSet = new HashSet<string>(requiredNames, StringComparer.Ordinal);
            JsonObject? sanitizedObject = null;
            var objChanged = false;

            foreach (var prop in value.EnumerateObject())
            {
                var childPath = $"{path}.{prop.Name}";
                if (!propSchemas.TryGetValue(prop.Name, out var childSchema))
                {
                    unknownPaths.Add(childPath);
                    unknownDetails.Add(FormatUnknownField(childPath, caseInsensitive, prop.Name));
                    continue;
                }

                if (!requiredSet.Contains(prop.Name) && prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                {
                    objChanged = true;
                    continue;
                }

                var childSanitized = ValidateAndSanitizeValue(
                    childPath,
                    childSchema,
                    rootSchema,
                    prop.Value,
                    missingPaths,
                    unknownPaths,
                    unknownDetails,
                    out var childChanged);
                if (childChanged)
                {
                    objChanged = true;
                }

                if (objChanged && sanitizedObject is null)
                {
                    sanitizedObject = CopyPriorJsonObjectProperties(value, prop.Name, requiredSet, propSchemas);
                }

                if (sanitizedObject is not null)
                {
                    sanitizedObject[prop.Name] = ToJsonNode(childChanged ? childSanitized : prop.Value);
                }
            }

            foreach (var reqName in requiredNames)
            {
                if (!value.TryGetProperty(reqName, out var reqVal)
                    || reqVal.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                {
                    missingPaths.Add($"{path}.{reqName}");
                }
            }

            if (objChanged)
            {
                sanitizedObject ??= CopyPriorJsonObjectProperties(value, stopProperty: null, requiredSet, propSchemas);
                changed = true;
                return JsonSerializer.SerializeToElement(sanitizedObject);
            }

            return value;
        }

        if (value.ValueKind == JsonValueKind.Array
            && resolvedSchema.ValueKind == JsonValueKind.Object
            && resolvedSchema.TryGetProperty("items", out var itemSchema))
        {
            var arrayItemsAreStructuredObjects = TryReadObjectProperties(itemSchema, rootSchema, out _, out _);
            JsonArray? sanitizedArray = null;
            var arrChanged = false;
            var idx = 0;
            foreach (var item in value.EnumerateArray())
            {
                var itemPath = $"{path}[{idx}]";
                if (arrayItemsAreStructuredObjects && item.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                {
                    missingPaths.Add(itemPath);
                    idx++;
                    continue;
                }

                var itemSanitized = ValidateAndSanitizeValue(
                    itemPath,
                    itemSchema,
                    rootSchema,
                    item,
                    missingPaths,
                    unknownPaths,
                    unknownDetails,
                    out var itemChanged);
                if (itemChanged)
                {
                    arrChanged = true;
                }

                if (arrChanged && sanitizedArray is null)
                {
                    sanitizedArray = new JsonArray();
                    var copyIndex = 0;
                    foreach (var prior in value.EnumerateArray())
                    {
                        if (copyIndex++ >= idx)
                        {
                            break;
                        }

                        sanitizedArray.Add(ToJsonNode(prior));
                    }
                }

                if (sanitizedArray is not null)
                {
                    sanitizedArray.Add(ToJsonNode(itemChanged ? itemSanitized : item));
                }

                idx++;
            }

            if (arrChanged && sanitizedArray is not null)
            {
                changed = true;
                return JsonSerializer.SerializeToElement(sanitizedArray);
            }
        }

        return value;
    }

    private static JsonObject CopyPriorJsonObjectProperties(
        JsonElement source,
        string? stopProperty,
        HashSet<string> requiredSet,
        Dictionary<string, JsonElement> propSchemas)
    {
        var obj = new JsonObject();
        foreach (var prop in source.EnumerateObject())
        {
            if (stopProperty is not null && string.Equals(prop.Name, stopProperty, StringComparison.Ordinal))
            {
                break;
            }

            if (!propSchemas.ContainsKey(prop.Name))
            {
                continue;
            }

            if (!requiredSet.Contains(prop.Name) && prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                continue;
            }

            obj[prop.Name] = ToJsonNode(prop.Value);
        }

        return obj;
    }

    private static JsonNode? ToJsonNode(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => JsonNode.Parse(element.GetRawText())
        };
    }

    private static bool TryReadObjectProperties(
        JsonElement schema,
        JsonElement rootSchema,
        out Dictionary<string, JsonElement> propertySchemas,
        out Dictionary<string, string> caseInsensitiveProperties)
    {
        var resolved = ResolveSchemaNode(schema, rootSchema);
        propertySchemas = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        caseInsensitiveProperties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (resolved.ValueKind != JsonValueKind.Object
            || !resolved.TryGetProperty("properties", out var propsElement)
            || propsElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var prop in propsElement.EnumerateObject())
        {
            propertySchemas[prop.Name] = prop.Value;
            caseInsensitiveProperties.TryAdd(prop.Name, prop.Name);
        }

        return true;
    }

    private static List<string> GetRequiredNames(JsonElement schema)
    {
        var required = new List<string>();
        if (schema.ValueKind == JsonValueKind.Object
            && schema.TryGetProperty("required", out var reqElement)
            && reqElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in reqElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var name = item.GetString();
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        required.Add(name);
                    }
                }
            }
        }

        return required;
    }

    private static string FormatUnknownField(
        string displayPath,
        IReadOnlyDictionary<string, string> caseInsensitiveProperties,
        string? rawKey = null)
    {
        var lookupKey = rawKey ?? displayPath;
        if (caseInsensitiveProperties.TryGetValue(lookupKey, out var canonical))
        {
            return $"'{displayPath}' (did you mean '{canonical}'?)";
        }

        string[] candidates = lookupKey.ToLowerInvariant() switch
        {
            "query" => ["sql", "keyword"],
            "pattern" or "search" or "term" or "text" => ["keyword", "column"],
            "objectname" or "tablename" or "table" or "procname" or "modulename" => ["name"],
            "sqltext" or "statement" or "command" => ["sql"],
            "file" or "path" => ["filePath", "sqlFile"],
            _ => []
        };
        foreach (var candidate in candidates)
        {
            if (caseInsensitiveProperties.TryGetValue(candidate, out var suggested))
            {
                return $"'{displayPath}' (did you mean '{suggested}'?)";
            }
        }

        return $"'{displayPath}'";
    }

    private static JsonElement ResolveSchemaNode(JsonElement schema, JsonElement rootSchema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return schema;
        }

        if (schema.TryGetProperty("$ref", out var refElement) && refElement.ValueKind == JsonValueKind.String)
        {
            var refPointer = refElement.GetString();
            if (!string.IsNullOrWhiteSpace(refPointer) && refPointer.StartsWith("#/", StringComparison.Ordinal))
            {
                var current = rootSchema;
                var segments = refPointer[2..].Split('/', StringSplitOptions.RemoveEmptyEntries);
                var resolved = true;
                foreach (var segment in segments)
                {
                    var unescaped = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                    if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(unescaped, out current))
                    {
                        resolved = false;
                        break;
                    }
                }

                if (resolved)
                {
                    return current;
                }
            }
        }

        return schema;
    }

    private static string[] GetAllowedParameterNames(JsonElement inputSchema, JsonElement rootSchema)
    {
        var resolved = ResolveSchemaNode(inputSchema, rootSchema);
        if (resolved.ValueKind != JsonValueKind.Object
            || !resolved.TryGetProperty("properties", out var props)
            || props.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        return props.EnumerateObject().Select(p => p.Name).ToArray();
    }

    private static Exception UnwrapException(Exception ex)
    {
        var current = ex;
        while (current is TargetInvocationException && current.InnerException is not null)
        {
            current = current.InnerException;
        }

        return current;
    }

    private static CallToolResult CreateErrorResult(
        string toolName,
        string errorCode,
        string message,
        string? detail,
        string? hint,
        object? errorDetails,
        SqlServerMcpOptions? options,
        SqlConnectionFactory? connectionFactory,
        IDictionary<string, JsonElement>? arguments,
        long elapsedMs,
        int? sqlErrorNumber = null,
        int? lineNumber = null,
        IReadOnlyList<string>? suggestions = null)
    {
        var effectiveOptions = options ?? new SqlServerMcpOptions
        {
            Server = "", Database = "", CredentialTarget = "", IsOffline = true
        };

        string? database = null;
        if (arguments is not null
            && arguments.TryGetValue("database", out var dbElem)
            && dbElem.ValueKind == JsonValueKind.String)
        {
            database = dbElem.GetString()!;
        }

        string? effectiveDb;
        try
        {
            effectiveDb = effectiveOptions.ResolveAllowedDatabase(database, connectionFactory?.CurrentDatabase);
        }
        catch
        {
            effectiveDb = effectiveOptions.Database;
        }

        return JsonResponse.ErrorResult(
            toolName,
            errorCode,
            message,
            effectiveOptions,
            connectionFactory?.CachedUserName,
            elapsedMs,
            detail,
            hint,
            sqlErrorNumber,
            lineNumber,
            suggestions,
            errorDetails,
            effectiveDb);
    }

    private static void LogFilterError(ILogger? logger, string toolName, string errorCode, string message)
    {
        logger?
            .ForContext("tool_name", toolName)
            .ForContext("error_code", errorCode)
            .ForContext("error_message", SensitiveDataRedactor.Redact(message))
            .Warning("MCP tool call blocked or failed in call filter");
    }

    private sealed record ValidationOutcome(ValidationFailure? Failure, Dictionary<string, JsonElement>? SanitizedArguments)
    {
        public static ValidationOutcome Success(Dictionary<string, JsonElement>? sanitized) => new(null, sanitized);

        public static ValidationOutcome Fail(ValidationFailure failure) => new(failure, null);
    }

    private sealed record ValidationFailure(
        string ErrorCode,
        string Message,
        string Detail,
        string Hint,
        object ErrorDetails);
}
