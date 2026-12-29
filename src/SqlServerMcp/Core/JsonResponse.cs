using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SqlServerMcp.Core;

public static class JsonResponse
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new SafeInt64JsonConverter() }
    };

    internal static readonly JsonSerializerOptions ContentOptions = new(Options)
    {
        WriteIndented = false
    };

    static JsonResponse()
    {
        Options.MakeReadOnly(populateMissingResolver: true);
        ContentOptions.MakeReadOnly(populateMissingResolver: true);
    }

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

    internal static JsonObject CreatePayload(object result, object? connectionContext)
    {
        var node = JsonSerializer.SerializeToNode(result, Options);
        var payload = node as JsonObject ?? new JsonObject { ["result"] = node };
        if (connectionContext is not null)
            payload["connectionContext"] = JsonSerializer.SerializeToNode(connectionContext, Options);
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

    internal static long MeasureUtf8<T>(T value, JsonSerializerOptions options)
    {
        using var countingStream = new CountingStream();
        JsonSerializer.Serialize(countingStream, value, options);
        return countingStream.BytesWritten;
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
