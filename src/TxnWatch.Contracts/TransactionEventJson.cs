using System.Text.Json;

namespace TxnWatch.Contracts;

/// <summary>
/// The one way to turn a <see cref="TransactionEvent"/> into bytes and back. Kafka-agnostic on
/// purpose: each app wraps it in its own client's serializer interface.
/// </summary>
public static class TransactionEventJson
{
    public static byte[] Serialize(TransactionEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return JsonSerializer.SerializeToUtf8Bytes(value, TransactionEventJsonContext.Default.TransactionEvent);
    }

    /// <exception cref="JsonException">
    /// Malformed JSON, a missing required field, a null where none is allowed, an unknown enum name,
    /// a timestamp without an offset, or an unsupported schemaVersion.
    /// </exception>
    public static TransactionEvent Deserialize(ReadOnlySpan<byte> utf8Json)
    {
        var value = JsonSerializer.Deserialize(utf8Json, TransactionEventJsonContext.Default.TransactionEvent)
            ?? throw new JsonException("Message body was the JSON literal null.");

        if (value.SchemaVersion != TransactionEvent.CurrentSchemaVersion)
        {
            throw new JsonException(
                $"Unsupported schemaVersion {value.SchemaVersion}; this reader understands {TransactionEvent.CurrentSchemaVersion}.");
        }

        return value;
    }

    /// <summary>
    /// Reads only the top-level <c>schemaVersion</c>, without deserializing the rest. A reader checks it first, so a
    /// future version 2 (with renamed fields, say) is recognised as "a version I don't support" rather than failing
    /// as "bad JSON": two different problems for whoever investigates.
    /// </summary>
    /// <returns>False when the body isn't a JSON object or has no numeric top-level <c>schemaVersion</c>.</returns>
    public static bool TryReadSchemaVersion(ReadOnlySpan<byte> utf8Json, out int schemaVersion)
    {
        schemaVersion = 0;
        try
        {
            var reader = new Utf8JsonReader(utf8Json);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            // Walk the top-level properties only; nested values are skipped whole.
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isVersion = reader.ValueTextEquals("schemaVersion"u8);
                if (!reader.Read())
                {
                    return false;
                }

                if (isVersion)
                {
                    return reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out schemaVersion);
                }

                reader.Skip();
            }

            return false;
        }
        catch (JsonException)
        {
            // Malformed before schemaVersion was reached: the full deserializer will report it properly.
            return false;
        }
    }
}
