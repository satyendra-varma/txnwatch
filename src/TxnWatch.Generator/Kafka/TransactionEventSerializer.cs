using Confluent.Kafka;
using TxnWatch.Contracts;

namespace TxnWatch.Generator.Kafka;

/// <summary>Adapts the Kafka-agnostic contract serializer to Confluent's interface.</summary>
internal sealed class TransactionEventSerializer : ISerializer<TransactionEvent>
{
    public byte[] Serialize(TransactionEvent data, SerializationContext context) => TransactionEventJson.Serialize(data);
}
