namespace TxnWatch.Generator.Kafka;

internal readonly record struct ProducerCounters(long Produced, long Delivered, long Failed)
{
    /// <summary>Handed to the client, outcome not known yet.</summary>
    public long InFlight => Produced - Delivered - Failed;
}
