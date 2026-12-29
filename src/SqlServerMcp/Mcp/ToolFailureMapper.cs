using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using Serilog;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Mcp;

internal static class ToolFailureMapper
{
    // A rejected call may have neither a selected target nor an active lease. Do not
    // look up another target or open a connection just to enrich this error.
    internal static CallToolResult FromFilter(string toolName, Exception error, JsonElement schema,
        SqlServerMcpOptions? options, SqlConnectionFactory? connectionFactory,
        IDictionary<string, JsonElement>? arguments, long elapsedMs, ILogger? logger)
    {
        var failure = error as SqlMcpException ?? InvocationError(toolName, schema, error);
        var message = error is SqlMcpException ? failure.Message : failure.Detail;
        logger?
            .ForContext("tool_name", toolName)
            .ForContext("error_code", failure.ErrorCode)
            .ForContext("error_message", SensitiveDataRedactor.Redact(message))
            .Warning("MCP tool call blocked or failed in call filter");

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

        return ToolResponse.ErrorResult(toolName, failure.ErrorCode, failure.Message, effectiveOptions,
            connectionFactory?.CachedUserName, elapsedMs, failure.Detail,
            failure.Hint ?? (failure.ErrorCode == ErrorCodes.SqlConnectionFailed
                ? SqlConnectionFactory.ConnectionFailedHint : null),
            failure.SqlErrorNumber, failure.LineNumber, failure.Suggestions, failure.ErrorDetails, effectiveDb);
    }

    private static SqlMcpException InvocationError(string toolName, JsonElement schema, Exception error)
    {
        while (error is TargetInvocationException { InnerException: { } inner }) error = inner;
        var isBindingError = error is JsonException or ArgumentException or FormatException or InvalidCastException;
        var errorCode = isBindingError ? ErrorCodes.ConfigInvalid : ErrorCodes.UnknownError;
        var message = isBindingError
            ? $"Invalid arguments for tool '{toolName}'."
            : $"Unexpected error invoking tool '{toolName}'.";
        var allowed = ToolArgumentValidator.GetAllowedParameterNames(schema, schema);
        var hint = allowed.Length > 0
            ? $"Verify argument names and JSON value types for '{toolName}'. Allowed parameters: {string.Join(", ", allowed)}."
            : $"Tool '{toolName}' accepts no parameters.";
        return new SqlMcpException(errorCode, message, error.Message, hint, errorDetails: new
        {
            stage = isBindingError ? "argument_binding" : "tool_invocation",
            exceptionType = error.GetType().Name,
            allowedParameters = allowed
        });
    }

    internal static async Task<CallToolResult> FromInvocationAsync(ToolPolicy policy, SqlBackend target,
        SqlMcpException failure, ILogger logger, string? sql, long elapsedMs, bool? readOnlyOverride)
    {
        var options = target.Options;
        var suggestions = await SuggestionsAsync(policy, target, logger, failure, sql);
        return ToolResponse.ErrorResult(policy.Name, failure.ErrorCode, failure.Message, options,
            target.Connections.CachedUserName, elapsedMs, failure.Detail,
            failure.Hint ?? SqlErrorCatalog.BuildSqlErrorHint(failure.ErrorCode),
            failure.SqlErrorNumber, failure.LineNumber, suggestions.Count > 0
                ? suggestions
                : SqlErrorCatalog.BuildSqlErrorSuggestions(failure.ErrorCode, options.Limits.MaxCommandTimeoutSeconds),
            failure.ErrorDetails, options.Database, readOnlyOverride);
    }

    private static async Task<IReadOnlyList<string>> SuggestionsAsync(ToolPolicy policy, SqlBackend target,
        ILogger logger, SqlMcpException error, string? sql)
    {
        // Reuse only this authorized target for column and object suggestions.
        if (error.Suggestions.Count != 0 || error.SqlErrorNumber is not (207 or 208) ||
            !policy.HasDatabase || !target.HasMetadata ||
            target.Options.Policy?.Has(SqlPermission.ViewDefinition) != true)
            return error.Suggestions;
        try
        {
            var line = policy.Name is "run_readonly_query" or "run_readonly_batch"
                ? error.LineNumber - 1 : error.LineNumber;
            return await target.Metadata.GetSqlErrorSuggestionsAsync(error.SqlErrorNumber.Value,
                error.Message, sql, CancellationToken.None, line);
        }
        catch (Exception lookup)
        {
            logger.ForContext("suggestion_error", lookup.GetType().Name).Debug("SQL error suggestion lookup failed");
            return [];
        }
    }
}
