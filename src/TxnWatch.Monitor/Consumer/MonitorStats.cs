namespace TxnWatch.Monitor.Consumer;

internal readonly record struct MonitorStatsSnapshot(long Processed, long Redelivered, long AlertsRaised, long DeadLettered, bool Paused);

/// <summary>
/// Counters since this process started, for the periodic stats line and for tests. Process-local by design:
/// the durable truth is in PostgreSQL and Kafka, which the report command reads.
/// </summary>
internal sealed class MonitorStats
{
    private long processed;
    private long redelivered;
    private long alertsRaised;
    private long deadLettered;
    private int paused;

    public void RecordProcessed(int alerts)
    {
        Interlocked.Increment(ref processed);
        Interlocked.Add(ref alertsRaised, alerts);
    }

    /// <summary>A redelivery the inbox recognised: already committed, skipped.</summary>
    public void RecordRedelivered() => Interlocked.Increment(ref redelivered);

    public void RecordDeadLettered() => Interlocked.Increment(ref deadLettered);

    public void SetPaused(bool value) => Interlocked.Exchange(ref paused, value ? 1 : 0);

    public MonitorStatsSnapshot Snapshot() => new(
        Interlocked.Read(ref processed),
        Interlocked.Read(ref redelivered),
        Interlocked.Read(ref alertsRaised),
        Interlocked.Read(ref deadLettered),
        Volatile.Read(ref paused) == 1);
}
