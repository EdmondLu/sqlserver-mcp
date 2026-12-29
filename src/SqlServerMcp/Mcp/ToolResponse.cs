using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Mcp;

internal static class ToolResponse
{
    public static CallToolResult SuccessResult(
        string toolName,
        object result,
        SqlServerMcpOptions options,
        string? login,
        long elapsedMs,
        string? database = null,
        bool? readOnlyOverride = null)
    {
        var payload = AddConnectionContext(result, options, login, elapsedMs, database, readOnlyOverride);
        return BuildCallToolResult(payload, options, isError: false);
    }

    internal static long GetSuccessPayloadLengthBytes(
        object result,
        SqlServerMcpOptions options,
        string? login = null,
        long elapsedMs = 0,
        string? database = null)
    {
        var payload = AddConnectionContext(result, options, login, elapsedMs, database);
        return Measure(BuildCallToolResult(payload, options, isError: false));
    }

    // Count exactly what the SDK writes for the result, excluding the outer JSON-RPC message.
    internal static long Measure(CallToolResult callToolResult) =>
        JsonResponse.MeasureUtf8(callToolResult, McpJsonUtilities.DefaultOptions);

    public static CallToolResult ErrorResult(
        string toolName,
        string errorCode,
        string message,
        SqlServerMcpOptions options,
        string? login,
        long elapsedMs,
        string? detail = null,
        string? hint = null,
        int? sqlErrorNumber = null,
        int? lineNumber = null,
        IReadOnlyList<string>? suggestions = null,
        object? errorDetails = null,
        string? database = null,
        bool? readOnlyOverride = null)
    {
        var safeMessage = SensitiveDataRedactor.Redact(message);
        var safeDetail = detail is null ? null : SensitiveDataRedactor.Redact(detail);
        var error = new
        {
            ok = false,
            errorCode,
            sqlErrorNumber,
            message = safeMessage,
            lineNumber,
            detail = safeDetail,
            hint,
            suggestions = suggestions ?? [],
            errorDetails
        };
        var payload = AddConnectionContext(error, options, login, elapsedMs, database, readOnlyOverride);
        return BuildCallToolResult(payload, options, isError: true);
    }

    private static CallToolResult BuildCallToolResult(
        JsonObject payload,
        SqlServerMcpOptions options,
        bool isError)
    {
        var format = ResponseOptions.NormalizeFormat(options.Response?.Format);
        return format switch
        {
            ResponseOptions.ContentJson => new CallToolResult
            {
                Content =
                [
                    new TextContentBlock
                    {
                        Text = JsonSerializer.Serialize(payload, JsonResponse.ContentOptions)
                    }
                ],
                IsError = isError
            },
            ResponseOptions.StructuredOnly => new CallToolResult
            {
                Content = [],
                StructuredContent = JsonSerializer.SerializeToElement(payload, JsonResponse.ContentOptions),
                IsError = isError
            },
            ResponseOptions.Dual => new CallToolResult
            {
                Content =
                [
                    new TextContentBlock
                    {
                        Text = JsonSerializer.Serialize(payload, JsonResponse.ContentOptions)
                    }
                ],
                StructuredContent = JsonSerializer.SerializeToElement(payload, JsonResponse.ContentOptions),
                IsError = isError
            },
            _ => throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                $"Unsupported response.format '{format}'.")
        };
    }

    private static JsonObject AddConnectionContext(
        object result,
        SqlServerMcpOptions options,
        string? login,
        long elapsedMs,
        string? database = null,
        bool? readOnlyOverride = null)
    {
        if (options.IsOffline) return JsonResponse.CreatePayload(result, null);

        return JsonResponse.CreatePayload(result, new
        {
            connection = options.ConnectionName,
            profile = options.Policy?.ProfileId,
            server = options.Server,
            database = string.IsNullOrWhiteSpace(database) ? options.Database : database,
            // ApplicationIntent is a driver routing hint, independent of MCP authorization.
            readOnly = readOnlyOverride ?? true,
            applicationIntent = readOnlyOverride == false ? "ReadWrite" : options.Connection.ApplicationIntent,
            login,
            asOfTime = DateTimeOffset.Now,
            elapsedMs,
            isolationLevel = "READ COMMITTED"
        });
    }
}
