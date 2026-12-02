using Confluent.Kafka;

namespace TxnWatch.Kafka;

/// <summary>
/// The one producer configuration in the solution. The generator's transaction producer and the monitor's
/// dead-letter producer both start from it, so a key lands on the same partition whoever produces it.
/// Every setting that differs from librdkafka's defaults has a reason in BUILD_NOTES.md.
/// </summary>
public static class KafkaProducerSettings
{
    public static ProducerConfig Create(string bootstrapServers, string clientId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bootstrapServers);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);

        return new ProducerConfig
        {
            BootstrapServers = bootstrapServers,
            ClientId = clientId,

            // Leader waits for all in-sync replicas before acknowledging: an acked message survives a broker loss.
            Acks = Acks.All,

            // Producer id + per-partition sequence numbers: broker drops duplicates caused by our own retries,
            // and ordering per partition survives retries. (Implies acks=all, retries>0, max.in.flight<=5.)
            EnableIdempotence = true,

            // Same key -> same partition as the Java client's default partitioner (murmur2).
            // librdkafka's default (consistent_random, CRC32) would put the same account on a different partition.
            Partitioner = Partitioner.Murmur2Random,

            // The client never asks the broker to create a missing topic (the broker refuses anyway).
            AllowAutoCreateTopics = false,
        };
    }
}
