namespace TxnWatch.Generator.Kafka;

internal enum TopicStatus
{
    Exists,
    Missing,
    BrokerUnreachable,
    Error,
}

internal readonly record struct TopicCheckResult(TopicStatus Status, int PartitionCount = 0, string? Reason = null);
