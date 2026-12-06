using Confluent.Kafka;
using Microsoft.Extensions.Logging;

namespace TxnWatch.Generator;

/// <summary>
/// Every log event the generator writes, source-generated: no boxing or string formatting when the
/// level is off (matters for the per-message Debug line), stable EventIds, and named properties
/// (AccountId, TransactionId, Partition, Offset) that Serilog keeps as structured fields.
/// </summary>
internal static partial class GeneratorLog
{
    [LoggerMessage(EventId = 1000, Level = LogLevel.Information,
        Message = "Generator starting: {MessagesPerSecond} msg/s over {NumberOfAccounts} accounts to topic {Topic} on {BootstrapServers} (seed: {RandomSeed})")]
    public static partial void Starting(this ILogger logger, double messagesPerSecond, int numberOfAccounts, string topic, string bootstrapServers, int? randomSeed);

    [LoggerMessage(EventId = 1001, Level = LogLevel.Information, Message = "Topic {Topic} found with {PartitionCount} partitions")]
    public static partial void TopicReady(this ILogger logger, string topic, int partitionCount);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Critical,
        Message = "Topic {Topic} does not exist. Topics are provisioned by the kafka-init container (docker compose up), never by this app. Check the Generator:Topic setting for a typo")]
    public static partial void TopicMissing(this ILogger logger, string topic);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Warning,
        Message = "Kafka at {BootstrapServers} is unreachable ({Reason}). Producing anyway: messages are buffered and the client keeps retrying")]
    public static partial void BrokerUnreachableAtStartup(this ILogger logger, string bootstrapServers, string? reason);

    [LoggerMessage(EventId = 1004, Level = LogLevel.Warning, Message = "Could not check topic {Topic}: {Reason}. Producing anyway")]
    public static partial void TopicCheckFailed(this ILogger logger, string topic, string? reason);

    [LoggerMessage(EventId = 1010, Level = LogLevel.Information,
        Message = "Injected scenario {Scenario} on {AccountId}: {TransactionCount} transactions")]
    public static partial void ScenarioInjected(this ILogger logger, string scenario, string accountId, int transactionCount);

    [LoggerMessage(EventId = 1020, Level = LogLevel.Information,
        Message = "Produced {Produced}, delivered {Delivered}, failed {Failed}, in flight {InFlight}")]
    public static partial void Stats(this ILogger logger, long produced, long delivered, long failed, long inFlight);

    [LoggerMessage(EventId = 1030, Level = LogLevel.Information,
        Message = "Shutting down: flushing {InFlight} in-flight messages (timeout {FlushTimeout})")]
    public static partial void Flushing(this ILogger logger, long inFlight, TimeSpan flushTimeout);

    [LoggerMessage(EventId = 1031, Level = LogLevel.Information,
        Message = "Flush complete. Produced {Produced}, delivered {Delivered}, failed {Failed}, undelivered {Undelivered}")]
    public static partial void Flushed(this ILogger logger, long produced, long delivered, long failed, int undelivered);

    [LoggerMessage(EventId = 1032, Level = LogLevel.Warning,
        Message = "{Undelivered} messages were still undelivered when the flush timed out (broker unreachable?). They are lost: the generator has no outbox")]
    public static partial void FlushIncomplete(this ILogger logger, int undelivered);

    [LoggerMessage(EventId = 2000, Level = LogLevel.Debug,
        Message = "Delivered {TransactionId} for {AccountId} to partition {Partition} at offset {Offset} ({Scenario})")]
    public static partial void TransactionProduced(this ILogger logger, string accountId, Guid transactionId, int partition, long offset, string scenario);

    [LoggerMessage(EventId = 2001, Level = LogLevel.Error,
        Message = "Delivery failed for {TransactionId} on {AccountId}: {ErrorCode} {Reason} (persistence: {PersistenceStatus})")]
    public static partial void DeliveryFailed(this ILogger logger, string accountId, Guid transactionId, ErrorCode errorCode, string reason, PersistenceStatus? persistenceStatus);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Error,
        Message = "Could not hand {TransactionId} for {AccountId} to the Kafka client: {ErrorCode} {Reason}")]
    public static partial void ProduceFailed(this ILogger logger, string accountId, Guid transactionId, ErrorCode errorCode, string reason);

    [LoggerMessage(EventId = 2003, Level = LogLevel.Warning, Message = "Kafka client's local queue is full; waiting before retrying")]
    public static partial void LocalQueueFull(this ILogger logger);

    [LoggerMessage(EventId = 2010, Message = "Kafka client error {ErrorCode}: {Reason} (the client retries automatically)")]
    public static partial void KafkaClientError(this ILogger logger, LogLevel level, ErrorCode errorCode, string reason);

    [LoggerMessage(EventId = 2011, Level = LogLevel.Critical,
        Message = "Fatal Kafka client error {ErrorCode}: {Reason}. Stopping; the producer instance can't recover")]
    public static partial void KafkaFatal(this ILogger logger, ErrorCode errorCode, string reason);

    [LoggerMessage(EventId = 2020, Message = "librdkafka [{Facility}] {KafkaMessage}")]
    public static partial void Librdkafka(this ILogger logger, LogLevel level, string facility, string kafkaMessage);
}
