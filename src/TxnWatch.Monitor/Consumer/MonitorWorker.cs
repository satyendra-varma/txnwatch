using System.Globalization;
using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TxnWatch.Kafka;
using TxnWatch.Monitor.Configuration;
using TxnWatch.Monitor.Processing;

namespace TxnWatch.Monitor.Consumer;

/// <summary>
/// The consume loop of consumer group aml-monitor. At-least-once, made effectively-once by the inbox:
/// <list type="bullet">
/// <item>An offset is stored only after its message is settled (committed to PostgreSQL, recognised as a redelivery,
/// or acknowledged by the DLQ). librdkafka auto-commits stored offsets every 5 s; revocation and shutdown commit
/// synchronously. A hard kill redelivers up to ~5 s of messages, which the inbox skips.</item>
/// <item>A message that fails on its own is retried, then dead-lettered so the partition keeps moving.</item>
/// <item>A broken environment (database down, DLQ unreachable) pauses every partition and holds the message, retrying
/// it on a backoff while still polling, so the member stays in the group and rebalances still run.</item>
/// </list>
/// The loop runs on its own thread: <c>Consume()</c> blocks, and host startup must not wait for it.
/// </summary>
internal sealed class MonitorWorker(
    IOptions<MonitorOptions> options,
    MessageHandler handler,
    MonitorStats stats,
    OutageBackoff backoff,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    ILogger<MonitorWorker> logger) : BackgroundService
{
    /// <summary>After Ctrl+C the current message gets this long to finish before its database work is cancelled.</summary>
    internal static readonly TimeSpan ProcessingGracePeriod = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan ConsumeTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TopicCheckTimeout = TimeSpan.FromSeconds(10);

    private readonly MonitorOptions options = options.Value;

    // Touched only on the consume thread (rebalance handlers run inside Consume, on that thread).
    private Outage? outage;
    private bool closing;
    private volatile bool fatalError;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Run(stoppingToken);
            }
#pragma warning disable CA1031 // Last line on the consume thread: log, set the exit code, stop the host.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                logger.ConsumerCrashed(ex);
                Environment.ExitCode = 1;
                lifetime.StopApplication();
            }
            finally
            {
                finished.SetResult();
            }
        })
        {
            Name = "aml-monitor-consumer",
            IsBackground = true,
        };

        thread.Start();
        return finished.Task;
    }

    internal static ConsumerConfig CreateConsumerConfig(MonitorOptions options, string clientId)
    {
        ArgumentNullException.ThrowIfNull(options);

        var config = new ConsumerConfig
        {
            BootstrapServers = options.BootstrapServers,
            GroupId = options.GroupId,
            ClientId = clientId,

            // A new group starts at the beginning of the topic: AML must not skip history it has never seen.
            AutoOffsetReset = AutoOffsetReset.Earliest,

            // Offsets: we decide WHAT may be committed (store after the DB commit), librdkafka decides WHEN (every 5 s).
            EnableAutoOffsetStore = false,
            EnableAutoCommit = true,
            AutoCommitIntervalMs = 5_000,

            MaxPollIntervalMs = (int)MonitorOptionsValidator.MaxPollInterval.TotalMilliseconds,
            AllowAutoCreateTopics = false,
        };

        if (options.GroupProtocol == MonitorGroupProtocol.Classic)
        {
            config.GroupProtocol = GroupProtocol.Classic;
            config.PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky;
            if (options.SessionTimeout is { } session)
            {
                config.SessionTimeoutMs = (int)session.TotalMilliseconds;
            }
        }
        else
        {
            // KIP-848: the broker assigns. Session timeout and assignor are broker settings and may not be set here.
            config.GroupProtocol = GroupProtocol.Consumer;
        }

        if (options.GroupInstanceId is { } instanceId)
        {
            config.GroupInstanceId = instanceId;
        }

        return config;
    }

    private void Run(CancellationToken stoppingToken)
    {
        // Database work for the current message is cancelled only when the grace period after Ctrl+C runs out.
        using var processing = new CancellationTokenSource();
        using var registration = stoppingToken.Register(() => processing.CancelAfter(ProcessingGracePeriod));

        var clientId = $"txnwatch-monitor-{Environment.ProcessId}";
        using var consumer = new ConsumerBuilder<byte[], byte[]>(CreateConsumerConfig(options, clientId))
            .SetErrorHandler(OnError)
            .SetLogHandler(OnLog)
            .SetPartitionsAssignedHandler(OnAssigned)
            .SetPartitionsRevokedHandler(OnRevoked)
            .SetPartitionsLostHandler(OnLost)
            .Build();

        var protocol = options.GroupProtocol.ToString();
        var staticMembership = options.GroupInstanceId is null ? string.Empty : $", group.instance.id {options.GroupInstanceId}";
        logger.Starting(Environment.ProcessId, options.GroupId, protocol, options.Topic, options.DeadLetterTopic, options.BootstrapServers, clientId, staticMembership);

        if (!TopicExists(consumer, options.Topic) || !TopicExists(consumer, options.DeadLetterTopic))
        {
            Environment.ExitCode = 2;
            lifetime.StopApplication();
            return;
        }

        consumer.Subscribe(options.Topic);
        var nextStatsAt = time.GetUtcNow() + options.StatsInterval;

        try
        {
            while (!stoppingToken.IsCancellationRequested && !fatalError)
            {
                if (outage is { } current && time.GetUtcNow() >= current.NextRetryAt)
                {
                    RetryHeld(consumer, current, processing.Token);
                }
                else
                {
                    PollOnce(consumer, processing.Token);
                }

                if (time.GetUtcNow() >= nextStatsAt)
                {
                    LogStats();
                    nextStatsAt = time.GetUtcNow() + options.StatsInterval;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.ShutdownInterruptedMessage();
        }

        if (fatalError)
        {
            // librdkafka says the instance is unusable after a fatal error: no commit, just release it.
            TryClose(consumer);
            return;
        }

        logger.ShuttingDown();
        closing = true;
        Commit(consumer, "shutdown");
        TryClose(consumer);

        var totals = stats.Snapshot();
        logger.Stopped(totals.Processed, totals.Redelivered, totals.AlertsRaised, totals.DeadLettered);
    }

    private void PollOnce(IConsumer<byte[], byte[]> consumer, CancellationToken cancellationToken)
    {
        var timeout = outage is { } current ? Min(ConsumeTimeout, current.NextRetryAt - time.GetUtcNow()) : ConsumeTimeout;

        ConsumeResult<byte[], byte[]>? result;
        try
        {
            result = consumer.Consume(timeout);
        }
        catch (ConsumeException ex) when (!ex.Error.IsFatal)
        {
            logger.ConsumeError(ex.Error.Code, ex.Error.Reason);
            return;
        }
        catch (ConsumeException ex)
        {
            OnFatal("consumer", ex.Error);
            return;
        }

        if (outage is { } during)
        {
            if (result is not null)
            {
                Rewind(consumer, during, result);
            }

            PauseNewlyAssigned(consumer, during);

            if (during.HeldDropped)
            {
                var resumed = consumer.Assignment;
                consumer.Resume(resumed);
                outage = null;
                stats.SetPaused(false);
                var held = during.Held;
                var pausedFor = time.GetUtcNow() - during.StartedAt;
                var resumedText = Format(resumed);
                logger.HeldMessageDropped(held.Partition.Value, held.Offset.Value, resumedText, pausedFor);
            }

            return;
        }

        if (result is not null)
        {
            Process(consumer, result, cancellationToken);
        }
    }

    private void Process(IConsumer<byte[], byte[]> consumer, ConsumeResult<byte[], byte[]> message, CancellationToken cancellationToken)
    {
        var (settled, attempt, error) = HandleUntilSettledOrOutage(message, firstAttempt: 1, cancellationToken);
        if (settled)
        {
            StoreOffset(consumer, message);
            return;
        }

        // Outage: pause everything we own and keep this message in hand.
        var paused = consumer.Assignment;
        consumer.Pause(paused);

        var now = time.GetUtcNow();
        var delay = backoff.Delay(1);
        outage = new Outage(message, attempt, now, paused) { Retries = 1, NextRetryAt = now + delay };
        stats.SetPaused(true);
        var pausedText = Format(paused);
        logger.OutagePaused(error ?? "unknown error", pausedText, message.Partition.Value, message.Offset.Value, delay);
    }

    private void RetryHeld(IConsumer<byte[], byte[]> consumer, Outage current, CancellationToken cancellationToken)
    {
        var (settled, attempt, error) = HandleUntilSettledOrOutage(current.Held, current.Attempt, cancellationToken);
        if (!settled)
        {
            current.Attempt = attempt;
            current.Retries++;
            var delay = backoff.Delay(current.Retries);
            current.NextRetryAt = time.GetUtcNow() + delay;
            logger.OutageContinues(current.Retries - 1, error ?? "unknown error", delay);
            return;
        }

        StoreOffset(consumer, current.Held);

        var resumed = consumer.Assignment;
        consumer.Resume(resumed);
        outage = null;
        stats.SetPaused(false);
        var pausedFor = time.GetUtcNow() - current.StartedAt;
        var resumedText = Format(resumed);
        logger.OutageResumed(current.Held.Partition.Value, current.Held.Offset.Value, pausedFor, resumedText);
    }

    /// <summary>Attempts the message until it is settled, or the environment fails (outage, with the attempt reached).</summary>
    private (bool Settled, int Attempt, string? Error) HandleUntilSettledOrOutage(
        ConsumeResult<byte[], byte[]> message, int firstAttempt, CancellationToken cancellationToken)
    {
        for (var attempt = firstAttempt; ; attempt++)
        {
            // Synchronous wait on purpose: this is the consume thread, and the generic host has no SynchronizationContext.
            var result = handler.HandleAsync(message, attempt, cancellationToken).GetAwaiter().GetResult();
            if (result.IsSettled)
            {
                return (true, attempt, null);
            }

            if (result.Status == HandleStatus.Outage)
            {
                return (false, attempt, result.Error);
            }

            // RetryMessage: the handler dead-letters on the last attempt, so this loop is bounded by MaxProcessingAttempts.
        }
    }

    /// <summary>
    /// During an outage, a message can still arrive: from a partition assigned after we paused, or one already
    /// buffered. Put its partition back to that offset and pause it, so nothing is skipped and order is kept.
    /// Only the first (lowest) offset per partition counts: later ones are behind it anyway.
    /// </summary>
    private void Rewind(IConsumer<byte[], byte[]> consumer, Outage current, ConsumeResult<byte[], byte[]> stray)
    {
        var partition = stray.TopicPartition;
        if (current.Paused.Add(partition))
        {
            consumer.Pause([partition]);
        }

        if (current.Rewound.TryGetValue(partition, out var earlier) && earlier <= stray.Offset.Value)
        {
            return;
        }

        consumer.Seek(stray.TopicPartitionOffset);
        current.Rewound[partition] = stray.Offset.Value;
        logger.StrayRewound(partition.Partition.Value, stray.Offset.Value);
    }

    private void PauseNewlyAssigned(IConsumer<byte[], byte[]> consumer, Outage current)
    {
        if (current.PendingPause.Count == 0)
        {
            return;
        }

        var toPause = current.PendingPause.Where(current.Paused.Add).ToList();
        current.PendingPause.Clear();
        if (toPause.Count > 0)
        {
            consumer.Pause(toPause);
            var pausedText = Format(toPause);
            logger.PausedNewlyAssigned(pausedText);
        }
    }

    private void StoreOffset(IConsumer<byte[], byte[]> consumer, ConsumeResult<byte[], byte[]> message)
    {
        try
        {
            // Stores offset + 1: the committed offset is always "the next message to read".
            consumer.StoreOffset(message);
        }
        catch (KafkaException ex) when (ex.Error.Code == ErrorCode.Local_State)
        {
            logger.StoreOffsetFailed(message.Partition.Value, message.Offset.Value, ex.Error.Reason);
        }
    }

    private void Commit(IConsumer<byte[], byte[]> consumer, string trigger)
    {
        try
        {
            var committed = consumer.Commit();
            var offsets = FormatOffsets(committed);
            logger.Committed(trigger, offsets);
        }
        catch (KafkaException ex) when (ex.Error.Code == ErrorCode.Local_NoOffset)
        {
            logger.NothingToCommit(trigger);
        }
        catch (KafkaException ex)
        {
            logger.CommitFailed(trigger, ex.Error.Code, ex.Error.Reason);
        }
    }

    private void OnAssigned(IConsumer<byte[], byte[]> consumer, List<TopicPartition> added)
    {
        // Both protocols we use are incremental: "added" is only what's new, Assignment is what we had before.
        var addedText = Format(added);
        var ownedText = Format(consumer.Assignment.Concat(added));
        logger.PartitionsAssigned(addedText, ownedText);
        outage?.PendingPause.AddRange(added);
    }

    private void OnRevoked(IConsumer<byte[], byte[]> consumer, List<TopicPartitionOffset> revoked)
    {
        var removed = revoked.Select(p => p.TopicPartition).ToList();
        var removedText = Format(removed);
        var keptText = Format(consumer.Assignment.Except(removed));
        logger.PartitionsRevoked(removedText, keptText);

        // A clean handover: we still own these partitions, so commit what we processed before letting go.
        if (!closing)
        {
            Commit(consumer, "revoke");
        }

        ForgetPartitions(removed);
    }

    private void OnLost(IConsumer<byte[], byte[]> consumer, List<TopicPartitionOffset> lost)
    {
        // Not ours any more, and the group may have moved on: a commit would fail or rewind the new owner.
        var removed = lost.Select(p => p.TopicPartition).ToList();
        var lostText = Format(removed);
        logger.PartitionsLost(lostText);
        ForgetPartitions(removed);
    }

    private void ForgetPartitions(List<TopicPartition> removed)
    {
        if (outage is not { } current)
        {
            return;
        }

        current.Paused.ExceptWith(removed);
        current.PendingPause.RemoveAll(removed.Contains);
        foreach (var partition in removed)
        {
            current.Rewound.Remove(partition);
        }

        if (removed.Contains(current.Held.TopicPartition))
        {
            current.HeldDropped = true;
        }
    }

    private bool TopicExists(IConsumer<byte[], byte[]> consumer, string topic)
    {
        var check = TopicProbe.Check(consumer.Handle, topic, TopicCheckTimeout);
        switch (check.Status)
        {
            case TopicStatus.Exists:
                logger.TopicReady(topic, check.PartitionCount);
                return true;
            case TopicStatus.Missing:
                logger.TopicMissing(topic);
                return false;
            case TopicStatus.BrokerUnreachable:
                logger.BrokerUnreachableAtStartup(options.BootstrapServers, check.Reason);
                return true;
            default:
                logger.TopicCheckFailed(topic, check.Reason);
                return true;
        }
    }

    private void LogStats()
    {
        var s = stats.Snapshot();
        logger.Stats(s.Processed, s.Redelivered, s.AlertsRaised, s.DeadLettered, s.Paused ? "yes" : "no");
    }

    private void TryClose(IConsumer<byte[], byte[]> consumer)
    {
        try
        {
            // Leaves the group now, so the partitions move at once instead of after the session timeout.
            consumer.Close();
        }
        catch (KafkaException ex)
        {
            logger.CommitFailed("close", ex.Error.Code, ex.Error.Reason);
        }
    }

    private void OnError(IConsumer<byte[], byte[]> _, Error error)
    {
        if (error.IsFatal)
        {
            OnFatal("consumer", error);
            return;
        }

        var level = KafkaClientLogging.ToLogLevel(error);
        logger.KafkaClientError(level, "consumer", error.Code, error.Reason);
    }

    private void OnFatal(string client, Error error)
    {
        logger.KafkaFatal(client, error.Code, error.Reason);
        fatalError = true;
        Environment.ExitCode = 3;
        lifetime.StopApplication();
    }

    private void OnLog(IConsumer<byte[], byte[]> _, LogMessage message)
    {
        var level = KafkaClientLogging.ToLogLevel(message);
        logger.Librdkafka(level, message.Facility, message.Message);
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b)
    {
        var smaller = a < b ? a : b;
        return smaller < TimeSpan.Zero ? TimeSpan.Zero : smaller;
    }

    internal static string Format(IEnumerable<TopicPartition> partitions) =>
        string.Join(",", partitions.Select(p => p.Partition.Value).Distinct().Order());

    internal static string FormatOffsets(IEnumerable<TopicPartitionOffset> offsets) =>
        string.Join(", ", offsets
            .OrderBy(o => o.Partition.Value)
            .Select(o => string.Create(CultureInfo.InvariantCulture, $"p{o.Partition.Value}@{o.Offset.Value}")));

    /// <summary>Consume-thread state while the environment is broken.</summary>
    private sealed class Outage(ConsumeResult<byte[], byte[]> held, int attempt, DateTimeOffset startedAt, IEnumerable<TopicPartition> paused)
    {
        public ConsumeResult<byte[], byte[]> Held { get; } = held;

        public int Attempt { get; set; } = attempt;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public int Retries { get; set; }

        public DateTimeOffset NextRetryAt { get; set; }

        /// <summary>Set by a rebalance handler: the held message's partition is no longer ours.</summary>
        public bool HeldDropped { get; set; }

        public HashSet<TopicPartition> Paused { get; } = [.. paused];

        public List<TopicPartition> PendingPause { get; } = [];

        public Dictionary<TopicPartition, long> Rewound { get; } = [];
    }
}
