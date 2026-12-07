namespace TxnWatch.Kafka;

/// <summary>
/// Activity tag names for Kafka spans, from the OpenTelemetry messaging semantic conventions, so a future
/// OpenTelemetry exporter (M4) shows them the way APM tools expect. Never the message key: it's an account id.
/// </summary>
public static class MessagingTags
{
    public const string System = "messaging.system";
    public const string SystemKafka = "kafka";
    public const string DestinationName = "messaging.destination.name";
    public const string Partition = "messaging.destination.partition.id";
    public const string Offset = "messaging.kafka.offset";
    public const string ConsumerGroup = "messaging.consumer.group.name";
}
