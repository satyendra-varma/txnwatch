using System.Text.Json;
using System.Text.Json.Serialization;

namespace TxnWatch.Contracts;

/// <summary>
/// Writes timestamps as UTC with a <c>Z</c> suffix. On read, accepts <c>Z</c> or an explicit offset
/// (normalized to UTC) and rejects timestamps with no offset, whose meaning would depend on the
/// reader's local time zone.
/// </summary>
internal sealed class UtcDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String
            || !reader.TryGetDateTime(out var parsed)
            || parsed.Kind == DateTimeKind.Unspecified)
        {
            throw new JsonException("Expected an ISO 8601 timestamp with 'Z' or an explicit UTC offset.");
        }

        return reader.GetDateTimeOffset().ToUniversalTime();
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.UtcDateTime);
    }
}
