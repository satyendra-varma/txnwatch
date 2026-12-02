using Confluent.Kafka;

namespace TxnWatch.Kafka;

public enum TopicStatus
{
    Exists,
    Missing,
    BrokerUnreachable,
    Error,
}

public readonly record struct TopicCheckResult(TopicStatus Status, int PartitionCount = 0, string? Reason = null);

/// <summary>
/// Fails fast on misconfiguration, tolerates outages: a missing topic is a config error (stop),
/// an unreachable broker is transient (the client keeps retrying). Topics are provisioned by kafka-init,
/// never created by an app.
/// </summary>
public static class TopicProbe
{
    /// <param name="handle">Any client's handle; the admin client borrows its connections.</param>
    public static TopicCheckResult Check(Handle handle, string topic, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);

        using var admin = new DependentAdminClientBuilder(handle).Build();
        try
        {
            var metadata = admin.GetMetadata(topic, timeout);
            var found = metadata.Topics.FirstOrDefault(t => t.Topic == topic);

            return found switch
            {
                null => new TopicCheckResult(TopicStatus.Missing),
                { Error.Code: ErrorCode.UnknownTopicOrPart } => new TopicCheckResult(TopicStatus.Missing),
                { Error.IsError: true } => new TopicCheckResult(TopicStatus.Error, Reason: found.Error.Reason),
                _ => new TopicCheckResult(TopicStatus.Exists, found.Partitions.Count),
            };
        }
        catch (KafkaException ex)
        {
            return new TopicCheckResult(TopicStatus.BrokerUnreachable, Reason: ex.Error.Reason);
        }
    }
}
