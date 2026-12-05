using TxnWatch.Contracts;

namespace TxnWatch.Monitor.Configuration;

/// <summary>Which consumer-group rebalance protocol the monitor speaks. Both are explained in BUILD_NOTES.</summary>
internal enum MonitorGroupProtocol
{
    /// <summary>KIP-848 (GA since librdkafka 2.12): the broker computes the assignment and hands it out through heartbeats.</summary>
    Consumer,

    /// <summary>Classic group protocol with the cooperative-sticky assignor: a client (the group leader) computes it.</summary>
    Classic,
}

/// <summary>Bound from the "Monitor" configuration section; validated at startup.</summary>
internal sealed class MonitorOptions
{
    public const string SectionName = "Monitor";

    /// <summary>127.0.0.1, not "localhost": see BUILD_NOTES (Windows resolves localhost to ::1 first).</summary>
    public string BootstrapServers { get; set; } = "127.0.0.1:9092";

    public string Topic { get; set; } = Topics.Transactions;

    public string DeadLetterTopic { get; set; } = Topics.TransactionsDeadLetter;

    public string GroupId { get; set; } = "aml-monitor";

    public MonitorGroupProtocol GroupProtocol { get; set; } = MonitorGroupProtocol.Consumer;

    /// <summary>
    /// Classic protocol only (null: librdkafka's 45 s). With the Consumer protocol the broker's
    /// <c>group.consumer.session.timeout.ms</c> decides, and the client may not set it.
    /// </summary>
    public TimeSpan? SessionTimeout { get; set; }

    /// <summary>
    /// Static membership (KIP-345), off by default. A member that restarts with the same id within the session
    /// timeout gets its partitions back without a rebalance. Two running monitors must never share one.
    /// </summary>
    public string? GroupInstanceId { get; set; }

    /// <summary>ISO 3166-1 alpha-2 codes. No code default: the list lives in configuration.</summary>
    public IList<string> HighRiskCountries { get; } = new List<string>();

    /// <summary>Attempts for a message whose processing keeps failing (not an outage) before it is dead-lettered.</summary>
    public int MaxProcessingAttempts { get; set; } = 3;

    /// <summary>First wait before retrying the held message during an outage; doubles up to <see cref="OutageMaxBackoff"/>.</summary>
    public TimeSpan OutageInitialBackoff { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan OutageMaxBackoff { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan StatsInterval { get; set; } = TimeSpan.FromSeconds(10);
}
