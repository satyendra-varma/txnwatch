using Confluent.Kafka;
using Microsoft.Extensions.Logging;

namespace TxnWatch.Monitor;

/// <summary>
/// Every log event the monitor writes, source-generated like the generator's: stable EventIds, no cost
/// when a level is off, and named properties that stay structured fields for any sink.
/// EventIds: 31xx database, 32xx consumer and rebalancing, 33xx processing, 34xx dead letters,
/// 35xx outage, 36xx stats and shutdown, 39xx Kafka client.
/// Per-message events run inside a scope carrying Partition, Offset, AccountId and TransactionId (see
/// MessageLogScope), so their own parameters avoid those names. Their TraceId and SpanId come from the
/// "process transactions" activity (Activity.Current), not from a property.
/// EventName = the method name. The EventIds are the stable contract: a rename keeps the id.
/// </summary>
internal static partial class MonitorLog
{
    // 31xx database

    [LoggerMessage(EventId = 3100, Level = LogLevel.Information,
        Message = "Database ready ({Environment}): {AppliedCount} migrations applied, latest {LatestMigration}")]
    public static partial void DatabaseReady(this ILogger logger, string environment, int appliedCount, string latestMigration);

    [LoggerMessage(EventId = 3101, Level = LogLevel.Warning,
        Message = "PostgreSQL is not reachable yet (attempt {Attempt}): {Reason}. Retrying in {Delay}")]
    public static partial void DatabaseNotReady(this ILogger logger, int attempt, TimeSpan delay, string reason);

    [LoggerMessage(EventId = 3102, Level = LogLevel.Warning,
        Message = "Database call failed, retry {Retry} in {Delay}: {Error}")]
    public static partial void DatabaseRetry(this ILogger logger, int retry, TimeSpan delay, string error);

    // 32xx consumer and rebalancing

    [LoggerMessage(EventId = 3200, Level = LogLevel.Information,
        Message = "Monitor starting (PID {ProcessId}): group {GroupId} ({GroupProtocol} protocol), topic {Topic}, DLQ {DeadLetterTopic}, Kafka {BootstrapServers}, client.id {ClientId}{StaticMembership}")]
    public static partial void Starting(this ILogger logger, int processId, string groupId, string groupProtocol, string topic,
        string deadLetterTopic, string bootstrapServers, string clientId, string staticMembership);

    [LoggerMessage(EventId = 3201, Level = LogLevel.Information, Message = "Topic {Topic} found with {PartitionCount} partitions")]
    public static partial void TopicReady(this ILogger logger, string topic, int partitionCount);

    [LoggerMessage(EventId = 3202, Level = LogLevel.Critical,
        Message = "Topic {Topic} does not exist. Topics are provisioned by the kafka-init container (docker compose up), never by this app. Check the Monitor settings for a typo")]
    public static partial void TopicMissing(this ILogger logger, string topic);

    [LoggerMessage(EventId = 3203, Level = LogLevel.Warning,
        Message = "Kafka at {BootstrapServers} is unreachable ({Reason}). Subscribing anyway: the client keeps retrying")]
    public static partial void BrokerUnreachableAtStartup(this ILogger logger, string bootstrapServers, string? reason);

    [LoggerMessage(EventId = 3204, Level = LogLevel.Warning, Message = "Could not check topic {Topic}: {Reason}. Subscribing anyway")]
    public static partial void TopicCheckFailed(this ILogger logger, string topic, string? reason);

    [LoggerMessage(EventId = 3210, Level = LogLevel.Information, Message = "Assigned +[{Added}], now owns [{Owned}]")]
    public static partial void PartitionsAssigned(this ILogger logger, string added, string owned);

    [LoggerMessage(EventId = 3211, Level = LogLevel.Information, Message = "Revoked -[{Removed}], keeps [{Kept}]")]
    public static partial void PartitionsRevoked(this ILogger logger, string removed, string kept);

    [LoggerMessage(EventId = 3212, Level = LogLevel.Warning,
        Message = "Partitions lost -[{Lost}] (session expired or member fenced): not committing. The group already gave them to another member, which restarts from the last committed offset")]
    public static partial void PartitionsLost(this ILogger logger, string lost);

    [LoggerMessage(EventId = 3213, Level = LogLevel.Information, Message = "Committed offsets on {Trigger}: {Offsets}")]
    public static partial void Committed(this ILogger logger, string trigger, string offsets);

    [LoggerMessage(EventId = 3214, Level = LogLevel.Debug, Message = "Nothing new to commit on {Trigger}")]
    public static partial void NothingToCommit(this ILogger logger, string trigger);

    [LoggerMessage(EventId = 3215, Level = LogLevel.Warning, Message = "Commit on {Trigger} failed: {Code} {Reason}. The next commit or the new owner covers it")]
    public static partial void CommitFailed(this ILogger logger, string trigger, ErrorCode code, string reason);

    [LoggerMessage(EventId = 3216, Level = LogLevel.Warning,
        Message = "Could not record the offset of p{MessagePartition}@{MessageOffset}: {Reason}. The partition was taken away; its new owner redelivers the message and the inbox absorbs it")]
    public static partial void StoreOffsetFailed(this ILogger logger, int messagePartition, long messageOffset, string reason);

    [LoggerMessage(EventId = 3217, Level = LogLevel.Warning, Message = "Consume error: {Code} {Reason}")]
    public static partial void ConsumeError(this ILogger logger, ErrorCode code, string reason);

    // 33xx processing (inside the message scope)

    [LoggerMessage(EventId = 3300, Level = LogLevel.Debug, Message = "Processed: {AlertCount} alerts")]
    public static partial void TransactionProcessed(this ILogger logger, int alertCount);

    [LoggerMessage(EventId = 3301, Level = LogLevel.Information, Message = "ALERT {RuleId}: {Reason}")]
    public static partial void AlertRaised(this ILogger logger, string ruleId, string reason);

    [LoggerMessage(EventId = 3302, Level = LogLevel.Information,
        Message = "Already processed: redelivered message skipped (its transaction and alerts were committed before)")]
    public static partial void AlreadyProcessed(this ILogger logger);

    [LoggerMessage(EventId = 3303, Level = LogLevel.Warning, Message = "{Conflict}")]
    public static partial void Conflict(this ILogger logger, string conflict);

    [LoggerMessage(EventId = 3304, Level = LogLevel.Warning,
        Message = "Processing failed (attempt {Attempt} of {MaxAttempts}): {Error}. Retrying")]
    public static partial void ProcessingFailed(this ILogger logger, int attempt, int maxAttempts, string error);

    [LoggerMessage(EventId = 3305, Level = LogLevel.Debug,
        Message = "No valid traceparent header: this message starts a new trace")]
    public static partial void TraceContextMissing(this ILogger logger);

    // 34xx dead letters (inside the message scope)

    [LoggerMessage(EventId = 3400, Level = LogLevel.Warning,
        Message = "Dead-lettered as {ErrorType} after {Attempts} attempt(s) to {DeadLetterTopic} p{DeadLetterPartition}@{DeadLetterOffset}: {Error}")]
    public static partial void DeadLettered(this ILogger logger, string errorType, int attempts, string deadLetterTopic,
        int deadLetterPartition, long deadLetterOffset, string error);

    // 35xx outage

    [LoggerMessage(EventId = 3500, Level = LogLevel.Error,
        Message = "OUTAGE: {Error}. Paused [{Paused}] and holding p{HeldPartition}@{HeldOffset}; retrying it in {Delay}. Nothing is committed or dead-lettered meanwhile")]
    public static partial void OutagePaused(this ILogger logger, string error, string paused, int heldPartition, long heldOffset, TimeSpan delay);

    [LoggerMessage(EventId = 3501, Level = LogLevel.Warning,
        Message = "Still paused (retry {Retry} failed): {Error}. Next retry in {Delay}")]
    public static partial void OutageContinues(this ILogger logger, int retry, string error, TimeSpan delay);

    [LoggerMessage(EventId = 3502, Level = LogLevel.Information,
        Message = "Outage over: p{HeldPartition}@{HeldOffset} processed after {PausedFor}. Resumed [{Resumed}]")]
    public static partial void OutageResumed(this ILogger logger, int heldPartition, long heldOffset, TimeSpan pausedFor, string resumed);

    [LoggerMessage(EventId = 3503, Level = LogLevel.Information,
        Message = "The held message p{HeldPartition}@{HeldOffset} is on a partition this monitor no longer owns: dropped it (the new owner reprocesses it from the committed offset). Resumed [{Resumed}] after {PausedFor}")]
    public static partial void HeldMessageDropped(this ILogger logger, int heldPartition, long heldOffset, string resumed, TimeSpan pausedFor);

    [LoggerMessage(EventId = 3504, Level = LogLevel.Debug,
        Message = "Paused during the outage: p{StrayPartition} rewound to offset {StrayOffset}")]
    public static partial void StrayRewound(this ILogger logger, int strayPartition, long strayOffset);

    [LoggerMessage(EventId = 3505, Level = LogLevel.Information,
        Message = "Newly assigned [{Added}] paused until the outage ends")]
    public static partial void PausedNewlyAssigned(this ILogger logger, string added);

    // 36xx stats and shutdown

    [LoggerMessage(EventId = 3600, Level = LogLevel.Information,
        Message = "Processed {Processed}, redelivered {Redelivered}, alerts {AlertsRaised}, dead-lettered {DeadLettered}, paused {Paused}")]
    public static partial void Stats(this ILogger logger, long processed, long redelivered, long alertsRaised, long deadLettered, string paused);

    [LoggerMessage(EventId = 3601, Level = LogLevel.Information,
        Message = "Shutting down: the current message is finished, committing offsets and leaving the group")]
    public static partial void ShuttingDown(this ILogger logger);

    [LoggerMessage(EventId = 3602, Level = LogLevel.Information,
        Message = "Left the group. Processed {Processed}, redelivered {Redelivered}, alerts {AlertsRaised}, dead-lettered {DeadLettered}")]
    public static partial void Stopped(this ILogger logger, long processed, long redelivered, long alertsRaised, long deadLettered);

    [LoggerMessage(EventId = 3603, Level = LogLevel.Critical, Message = "The consume loop crashed. Stopping (exit code 1)")]
    public static partial void ConsumerCrashed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3604, Level = LogLevel.Information,
        Message = "Shutdown grace period ran out mid-message: it was not recorded and will be redelivered on the next start")]
    public static partial void ShutdownInterruptedMessage(this ILogger logger);

    // 39xx Kafka client

    [LoggerMessage(EventId = 3900, Level = LogLevel.Critical, Message = "Fatal Kafka error in the {Client}: {Code} {Reason}. Stopping (exit code 3)")]
    public static partial void KafkaFatal(this ILogger logger, string client, ErrorCode code, string reason);

    [LoggerMessage(EventId = 3901, Message = "Kafka {Client} error: {Code} {Reason}")]
    public static partial void KafkaClientError(this ILogger logger, LogLevel level, string client, ErrorCode code, string reason);

    [LoggerMessage(EventId = 3902, Message = "librdkafka {Facility}: {KafkaMessage}")]
    public static partial void Librdkafka(this ILogger logger, LogLevel level, string facility, string kafkaMessage);
}
