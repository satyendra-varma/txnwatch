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
}
