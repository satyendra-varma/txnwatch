using System.Globalization;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TxnWatch.Contracts;
using TxnWatch.Kafka;
using TxnWatch.Monitor.Configuration;
using TxnWatch.Monitor.Persistence;
using TxnWatch.Monitor.Processing;

namespace TxnWatch.Monitor.Report;

/// <summary>Kafka or PostgreSQL can't be read: the report has nothing to judge (exit code 2).</summary>
internal sealed class ReportSourceException : Exception
{
    public ReportSourceException()
    {
    }

    public ReportSourceException(string message)
        : base(message)
    {
    }

    public ReportSourceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Reads everything the report needs, and changes nothing:
/// <list type="bullet">
/// <item>Both topics, low to high watermark, with a throwaway consumer: manual assignment, auto-commit off, never joins
/// the monitor's group. "Sent" must come from Kafka: a count from the database can't see a message the monitor skipped,
/// which is exactly the bug the crash test hunts.</item>
/// <item>The group's committed offsets, through the admin API (read-only).</item>
/// <item>Transactions and alerts from PostgreSQL.</item>
/// </list>
/// </summary>
internal sealed class ReportDataSource(IOptions<MonitorOptions> options, IDbContextFactory<MonitorDbContext> contextFactory)
{
    private static readonly TimeSpan KafkaTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The scan gives up if a partition stops yielding messages before its high watermark.</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(15);

    private readonly MonitorOptions options = options.Value;

    /// <exception cref="ReportSourceException">Kafka or PostgreSQL can't be read.</exception>
    public async Task<ReportInputs> LoadAsync(CancellationToken cancellationToken)
    {
        var (messages, deadLetters, partitions) = await ReadKafkaAsync(cancellationToken);
        var (transactions, alerts, duplicates) = await ReadDatabaseAsync(cancellationToken);

        return new ReportInputs(options.Topic, options.DeadLetterTopic, options.GroupId, messages, deadLetters, transactions, alerts, duplicates, partitions);
    }

    private async Task<(List<SourceMessage>, List<DeadLetterRecord>, List<PartitionPosition>)> ReadKafkaAsync(CancellationToken cancellationToken)
    {
        var config = new ConsumerConfig
        {
            BootstrapServers = options.BootstrapServers,
            ClientId = $"txnwatch-report-{Environment.ProcessId}",

            // Required by the client, never used: assign() doesn't join a group and nothing is committed.
            GroupId = $"txnwatch-report-{Guid.NewGuid():N}",
            EnableAutoCommit = false,
            EnableAutoOffsetStore = false,
            EnablePartitionEof = true,
            AllowAutoCreateTopics = false,
        };

        using var consumer = new ConsumerBuilder<byte[], byte[]>(config).SetLogHandler((_, _) => { }).Build();
        using var admin = new DependentAdminClientBuilder(consumer.Handle).Build();

        try
        {
            var sourcePartitions = Partitions(admin, options.Topic);
            var deadLetterPartitions = Partitions(admin, options.DeadLetterTopic);

            var positions = new List<PartitionPosition>();
            var committed = await CommittedOffsetsAsync(admin, sourcePartitions);
            foreach (var tp in sourcePartitions)
            {
                var watermarks = consumer.QueryWatermarkOffsets(tp, KafkaTimeout);
                positions.Add(Position(tp.Partition.Value, watermarks, committed));
            }

            var messages = new List<SourceMessage>();
            var deadLetters = new List<DeadLetterRecord>();
            Scan(consumer, sourcePartitions.Concat(deadLetterPartitions).ToList(), record =>
            {
                if (record.Topic == options.Topic)
                {
                    messages.Add(ToSourceMessage(record));
                }
                else
                {
                    deadLetters.Add(ToDeadLetter(record));
                }
            }, cancellationToken);

            return (messages, deadLetters, positions);
        }
        catch (KafkaException ex)
        {
            throw new ReportSourceException($"Kafka at {options.BootstrapServers} can't be read: {ex.Error.Code} {ex.Error.Reason}. Is 'docker compose up -d' running?", ex);
        }
        finally
        {
            consumer.Close();
        }
    }

    private static List<TopicPartition> Partitions(IAdminClient admin, string topic)
    {
        var metadata = admin.GetMetadata(topic, KafkaTimeout).Topics.SingleOrDefault(t => t.Topic == topic);
        if (metadata is null || metadata.Error.Code == ErrorCode.UnknownTopicOrPart || metadata.Partitions.Count == 0)
        {
            throw new ReportSourceException($"Topic {topic} does not exist. Topics are created by kafka-init: run 'docker compose up -d'.");
        }

        return metadata.Partitions.Select(p => new TopicPartition(topic, p.PartitionId)).OrderBy(p => p.Partition.Value).ToList();
    }

    /// <summary>
    /// A partition the group never committed on has no entry in <paramref name="committed"/>: its position is null
    /// ("none"), not 0. Offset 0 would claim the group had read from the very start, and with retention past offset 0
    /// the lag would count messages that no longer exist.
    /// </summary>
    internal static PartitionPosition Position(int partition, WatermarkOffsets watermarks, IReadOnlyDictionary<int, long> committed) =>
        new(partition, watermarks.Low.Value, watermarks.High.Value, committed.TryGetValue(partition, out var offset) ? offset : null);

    private async Task<Dictionary<int, long>> CommittedOffsetsAsync(IAdminClient admin, List<TopicPartition> partitions)
    {
        var results = await admin.ListConsumerGroupOffsetsAsync(
            [new ConsumerGroupTopicPartitions(options.GroupId, partitions)],
            new ListConsumerGroupOffsetsOptions { RequestTimeout = KafkaTimeout });

        return results.Single().Partitions
            .Where(p => p.Offset.Value >= 0) // Offset.Unset: the group never committed on this partition
            .ToDictionary(p => p.Partition.Value, p => p.Offset.Value);
    }

    /// <summary>Reads every assigned partition from its low to its high watermark (as of the start of the scan).</summary>
    private static void Scan(IConsumer<byte[], byte[]> consumer, List<TopicPartition> partitions, Action<ConsumeResult<byte[], byte[]>> onRecord, CancellationToken cancellationToken)
    {
        var remaining = new Dictionary<TopicPartition, long>();
        var assignment = new List<TopicPartitionOffset>();
        foreach (var tp in partitions)
        {
            var watermarks = consumer.QueryWatermarkOffsets(tp, KafkaTimeout);
            if (watermarks.High.Value > watermarks.Low.Value)
            {
                remaining[tp] = watermarks.High.Value;
                assignment.Add(new TopicPartitionOffset(tp, watermarks.Low));
            }
        }

        if (assignment.Count == 0)
        {
            return;
        }

        consumer.Assign(assignment);
        var lastProgress = DateTime.UtcNow;
        while (remaining.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = consumer.Consume(TimeSpan.FromMilliseconds(500));
            if (result is null)
            {
                if (DateTime.UtcNow - lastProgress > IdleTimeout)
                {
                    var stuck = string.Join(", ", remaining.Keys.Select(k => k.ToString()));
                    throw new ReportSourceException($"Reading {stuck} stalled before the end of the topic.");
                }

                continue;
            }

            lastProgress = DateTime.UtcNow;
            if (!remaining.TryGetValue(result.TopicPartition, out var end))
            {
                continue;
            }

            if (!result.IsPartitionEOF && result.Offset.Value < end)
            {
                onRecord(result);
            }

            if (result.IsPartitionEOF || result.Offset.Value >= end - 1)
            {
                remaining.Remove(result.TopicPartition);
            }
        }
    }

    private static SourceMessage ToSourceMessage(ConsumeResult<byte[], byte[]> record)
    {
        var key = record.Message.Key is { } k ? System.Text.Encoding.UTF8.GetString(k) : null;
        var transactionId = MessageParser.Parse(record.Message.Key, record.Message.Value) is ParsedMessage parsed
            ? parsed.Transaction.TransactionId
            : (Guid?)null;

        return new SourceMessage(record.Partition.Value, record.Offset.Value, key, record.Message.Headers.GetLastString(MessageHeaders.DemoScenario), transactionId);
    }

    private static DeadLetterRecord ToDeadLetter(ConsumeResult<byte[], byte[]> record)
    {
        var headers = record.Message.Headers;
        return new DeadLetterRecord(
            headers.GetLastString(DeadLetterHeaders.ErrorType),
            headers.GetLastString(DeadLetterHeaders.OriginalTopic),
            int.TryParse(headers.GetLastString(DeadLetterHeaders.OriginalPartition), NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : null,
            long.TryParse(headers.GetLastString(DeadLetterHeaders.OriginalOffset), NumberStyles.None, CultureInfo.InvariantCulture, out var o) ? o : null,
            headers.GetLastString(MessageHeaders.DemoScenario));
    }

    private async Task<(List<StoredTransaction>, List<StoredAlert>, int)> ReadDatabaseAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);

            var transactions = await db.Transactions.AsNoTracking()
                .Select(t => new StoredTransaction(t.TransactionId, t.AccountId, t.DemoScenario, t.SourcePartition, t.SourceOffset))
                .ToListAsync(cancellationToken);

            var alerts = await (
                    from a in db.Alerts.AsNoTracking()
                    join t in db.Transactions on a.TransactionId equals t.TransactionId
                    select new StoredAlert(a.TransactionId, a.AccountId, a.RuleId, t.DemoScenario))
                .ToListAsync(cancellationToken);

            // The UNIQUE (transaction_id, rule_id) index makes this 0 by construction; the query is the evidence.
            var duplicates = await db.Alerts.AsNoTracking()
                .GroupBy(a => new { a.TransactionId, a.RuleId })
                .Where(g => g.Count() > 1)
                .CountAsync(cancellationToken);

            return (transactions, alerts, duplicates);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && FailureClassifier.Classify(ex) == FailureKind.Outage)
        {
            throw new ReportSourceException(
                $"PostgreSQL can't be read: {ExceptionText.Describe(ex)}. Is the postgres container up, and has the monitor run once (it applies the migrations)?", ex);
        }
    }
}
