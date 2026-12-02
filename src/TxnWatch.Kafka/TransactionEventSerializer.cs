using Confluent.Kafka;
using TxnWatch.Contracts;

namespace TxnWatch.Kafka;

/// <summary>Adapts the Kafka-agnostic contract serializer to Confluent's interface.</summary>
public sealed class TransactionEventSerializer : ISerializer<TransactionEvent>
{
    public byte[] Serialize(TransactionEvent data, SerializationContext context) => TransactionEventJson.Serialize(data);
}
