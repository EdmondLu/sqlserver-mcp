using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SqlServerMcp.Infrastructure;

// JavaScript clients must not round SQL bigint identifiers while parsing JSON tool results.
internal sealed class SafeInt64JsonConverter : JsonConverter<long>
{
    internal const long MaxSafeInteger = 9_007_199_254_740_991;

    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.TokenType == JsonTokenType.String
            ? long.Parse(reader.GetString()!, CultureInfo.InvariantCulture)
            : reader.GetInt64();

    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options)
    {
        if (value is > MaxSafeInteger or < -MaxSafeInteger)
        {
            writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            writer.WriteNumberValue(value);
        }
    }
}
