using Confluent.Kafka;
using Confluent.Kafka.Admin;

namespace TxnWatch.IntegrationTests;

/// <summary>Reads and administers Kafka from the outside (never joins the monitor's group): what the tests assert against.</summary>
internal sealed class KafkaProbe(string bootstrapServers)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>Every record of a topic from the start to the high watermark as of now.</summary>
    public List<ConsumeResult<byte[], byte[]>> ReadAll(string topic)
    {
        using var consumer = NewConsumer();
        var partitions = PartitionsOf(consumer, topic);

        var remaining = new Dictionary<TopicPartition, long>();
        var assignment = new List<TopicPartitionOffset>();
        foreach (var tp in partitions)
        {
            var watermarks = consumer.QueryWatermarkOffsets(tp, Timeout);
            if (watermarks.High.Value > watermarks.Low.Value)
            {
                remaining[tp] = watermarks.High.Value;
                assignment.Add(new TopicPartitionOffset(tp, watermarks.Low));
            }
        }

        var records = new List<ConsumeResult<byte[], byte[]>>();
        if (assignment.Count == 0)
        {
            return records;
        }

        consumer.Assign(assignment);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (remaining.Count > 0)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new Xunit.Sdk.XunitException($"Reading topic {topic} stalled; still waiting for {string.Join(", ", remaining.Select(r => $"{r.Key} up to {r.Value}"))}.");
            }

            var result = consumer.Consume(TimeSpan.FromMilliseconds(500));
            if (result?.Message is null)
            {
                continue;
            }

            records.Add(result);
            if (remaining.TryGetValue(result.TopicPartition, out var end) && result.Offset.Value >= end - 1)
            {
                remaining.Remove(result.TopicPartition);
            }
        }

        return records;
    }

    /// <summary>High watermark (next offset to be written) per partition.</summary>
    public Dictionary<int, long> HighWatermarks(string topic)
    {
        using var consumer = NewConsumer();
        return PartitionsOf(consumer, topic).ToDictionary(
            tp => tp.Partition.Value,
            tp => consumer.QueryWatermarkOffsets(tp, Timeout).High.Value);
    }

    /// <summary>The group's committed offset per partition (next offset to read); a partition without a commit counts as 0 (nothing consumed yet; a partition that never got a message has no commit at all).</summary>
    public async Task<Dictionary<int, long>> CommittedOffsetsAsync(string groupId, string topic, int partitions)
    {
        using var admin = NewAdmin();
        var tps = Enumerable.Range(0, partitions).Select(p => new TopicPartition(topic, p)).ToList();
        var results = await admin.ListConsumerGroupOffsetsAsync(
            [new ConsumerGroupTopicPartitions(groupId, tps)],
            new ListConsumerGroupOffsetsOptions { RequestTimeout = Timeout });

        var committed = Enumerable.Range(0, partitions).ToDictionary(p => p, _ => 0L);
        foreach (var tpo in results.Single().Partitions.Where(p => p.Offset.Value >= 0))
        {
            committed[tpo.Partition.Value] = tpo.Offset.Value;
        }

        return committed;
    }

    /// <summary>
    /// Sets the group's committed offsets to the start of every partition (what "start over" does). Kafka refuses it
    /// while the group has members, and a member that just left takes a moment to disappear, so this retries.
    /// </summary>
    public async Task ResetToEarliestAsync(string groupId, string topic, int partitions, TimeSpan timeout)
    {
        using var admin = NewAdmin();
        var earliest = Enumerable.Range(0, partitions)
            .Select(p => new TopicPartitionOffset(topic, p, Offset.Beginning))
            .ToList();

        using (var consumer = NewConsumer())
        {
            earliest = earliest
                .Select(tpo => new TopicPartitionOffset(tpo.TopicPartition, consumer.QueryWatermarkOffsets(tpo.TopicPartition, Timeout).Low))
                .ToList();
        }

        var deadline = DateTime.UtcNow + timeout;
        string lastError;
        while (true)
        {
            try
            {
                await admin.AlterConsumerGroupOffsetsAsync(
                    [new ConsumerGroupTopicPartitionOffsets(groupId, earliest)],
                    new AlterConsumerGroupOffsetsOptions { RequestTimeout = Timeout });
                return;
            }
            catch (AlterConsumerGroupOffsetsException ex)
            {
                lastError = string.Join("; ", ex.Results.Select(r => r.Error?.Reason ?? "?"));
            }
            catch (KafkaException ex)
            {
                lastError = ex.Error.Reason;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new Xunit.Sdk.XunitException($"Could not reset offsets of group {groupId} to earliest within {timeout.TotalSeconds:0} s. Last error: {lastError}");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }
    }

    private IAdminClient NewAdmin() => new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrapServers }).Build();

    private IConsumer<byte[], byte[]> NewConsumer() => new ConsumerBuilder<byte[], byte[]>(new ConsumerConfig
    {
        BootstrapServers = bootstrapServers,
        GroupId = $"test-probe-{Guid.NewGuid():N}", // required by the client, never joined: Assign() only
        EnableAutoCommit = false,
        AllowAutoCreateTopics = false,
    }).SetLogHandler((_, _) => { }).Build();

    private static List<TopicPartition> PartitionsOf(IConsumer<byte[], byte[]> consumer, string topic)
    {
        using var admin = new DependentAdminClientBuilder(consumer.Handle).Build();
        var metadata = admin.GetMetadata(topic, Timeout).Topics.Single(t => t.Topic == topic);
        return metadata.Partitions.Select(p => new TopicPartition(topic, p.PartitionId)).ToList();
    }
}
