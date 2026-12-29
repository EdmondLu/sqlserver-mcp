using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using SqlServerMcp.Configuration;

namespace SqlServerMcp.Infrastructure;

public static class JsonResponse
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new SafeInt64JsonConverter() }
    };

    private static readonly JsonSerializerOptions ContentOptions = new(Options)
    {
        WriteIndented = false
    };

    public static string Success(object result)
    {
        return JsonSerializer.Serialize(result, Options);
    }

    public static string Error(string errorCode, string message, string? detail = null, string? hint = null)
    {
        var safeMessage = SensitiveDataRedactor.Redact(message);
        var safeDetail = detail is null ? null : SensitiveDataRedactor.Redact(detail);
        return JsonSerializer.Serialize(
            new
            {
                ok = false,
                errorCode,
                message = safeMessage,
                detail = safeDetail,
                hint
            },
            Options);
    }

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

    internal static long Measure(CallToolResult callToolResult)
    {
        using var countingStream = new CountingStream();
        JsonSerializer.Serialize(countingStream, callToolResult, McpJsonUtilities.DefaultOptions);
        return countingStream.BytesWritten;
    }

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
                        Text = JsonSerializer.Serialize(payload, ContentOptions)
                    }
                ],
                IsError = isError
            },
            ResponseOptions.StructuredOnly => new CallToolResult
            {
                Content = [],
                StructuredContent = JsonSerializer.SerializeToElement(payload, ContentOptions),
                IsError = isError
            },
            ResponseOptions.Dual => new CallToolResult
            {
                Content =
                [
                    new TextContentBlock
                    {
                        Text = JsonSerializer.Serialize(payload, ContentOptions)
                    }
                ],
                StructuredContent = JsonSerializer.SerializeToElement(payload, ContentOptions),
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
        var node = JsonSerializer.SerializeToNode(result, Options);
        var payload = node as JsonObject ?? new JsonObject { ["result"] = node };
        if (options.IsOffline)
        {
            RedactErrorStrings(payload, insideErrorField: false);
            return payload;
        }
        var actualDatabase = string.IsNullOrWhiteSpace(database) ? options.Database : database;
        payload["connectionContext"] = JsonSerializer.SerializeToNode(
            new
            {
                connection = options.ConnectionName,
                profile = options.Policy?.ProfileId,
                server = options.Server,
                database = actualDatabase,
                // ApplicationIntent is a driver routing hint, independent of MCP authorization.
                readOnly = readOnlyOverride ?? true,
                applicationIntent = readOnlyOverride == false ? "ReadWrite" : options.Connection.ApplicationIntent,
                login,
                asOfTime = DateTimeOffset.Now,
                elapsedMs,
                isolationLevel = "READ COMMITTED"
            },
            Options);
        RedactErrorStrings(payload, insideErrorField: false);
        return payload;
    }

    private static void RedactErrorStrings(JsonNode? node, bool insideErrorField)
    {
        switch (node)
        {
            case JsonObject jsonObject:
                foreach (var property in jsonObject.ToArray())
                {
                    var propertyIsErrorField = insideErrorField || IsErrorField(property.Key);
                    if (property.Value is JsonValue value
                        && propertyIsErrorField
                        && value.TryGetValue<string>(out var text))
                    {
                        jsonObject[property.Key] = SensitiveDataRedactor.Redact(text);
                    }
                    else
                    {
                        RedactErrorStrings(property.Value, propertyIsErrorField);
                    }
                }

                break;
            case JsonArray jsonArray:
                foreach (var item in jsonArray)
                {
                    RedactErrorStrings(item, insideErrorField);
                }

                break;
        }
    }

    private static bool IsErrorField(string name)
    {
        return name.Equals("message", StringComparison.OrdinalIgnoreCase)
               || name.Equals("detail", StringComparison.OrdinalIgnoreCase)
               || name.Equals("details", StringComparison.OrdinalIgnoreCase)
               || name.Equals("error", StringComparison.OrdinalIgnoreCase)
               || name.Equals("errorMessage", StringComparison.OrdinalIgnoreCase)
               || name.Equals("hint", StringComparison.OrdinalIgnoreCase)
               || name.Equals("suggestions", StringComparison.OrdinalIgnoreCase)
               || name.Equals("errorDetails", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class CountingStream : Stream
    {
        public long BytesWritten { get; private set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => BytesWritten;

        public override long Position
        {
            get => BytesWritten;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            BytesWritten += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            BytesWritten += buffer.Length;
        }
    }
}
