using Confluent.Kafka;
using TxnWatch.Generator.Configuration;

namespace TxnWatch.Generator.Kafka;

/// <summary>Every producer setting that differs from librdkafka's defaults, each with a reason in BUILD_NOTES.md.</summary>
internal static class KafkaProducerConfig
{
    public static ProducerConfig Create(GeneratorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        return new ProducerConfig
        {
            BootstrapServers = options.BootstrapServers,
            ClientId = "txnwatch-generator",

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
