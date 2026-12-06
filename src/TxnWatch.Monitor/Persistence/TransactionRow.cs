using TxnWatch.Domain;

namespace TxnWatch.Monitor.Persistence;

/// <summary>
/// One processed transaction. The row is also the inbox entry: its primary key is the TransactionId, and
/// inserting it is how the monitor learns whether a message is new (1 row) or a redelivery (0 rows).
/// </summary>
internal sealed class TransactionRow
{
    public required Guid TransactionId { get; init; }

    public required string AccountId { get; init; }

    /// <summary>Event time, stored at PostgreSQL's precision (microseconds).</summary>
    public required DateTimeOffset OccurredAt { get; init; }

    public required decimal Amount { get; init; }

    public required string Currency { get; init; }

    public required TransactionType Type { get; init; }

    public required Channel Channel { get; init; }

    public required string CounterpartyCountry { get; init; }

    /// <summary>
    /// The x-demo-scenario header, kept only so the report can compare what was injected with what was
    /// detected. No rule reads it; in production the header doesn't exist and this is null.
    /// </summary>
    public string? DemoScenario { get; init; }

    /// <summary>Where the message came from: traceability from an alert back to the Kafka record.</summary>
    public required int SourcePartition { get; init; }

    public required long SourceOffset { get; init; }

    public required DateTimeOffset ProcessedAt { get; init; }

    /// <summary>
    /// The W3C TraceId (32 hex) the message was processed under: from an alert or a transaction to its whole journey
    /// in Splunk. Not part of the redelivery comparison: a re-publish may carry a new trace for the same transaction,
    /// and the first one is kept. Null for rows from before M3.
    /// </summary>
    public string? TraceId { get; init; }

    public Transaction ToDomain() =>
        new(TransactionId, AccountId, OccurredAt, Amount, Currency, Type, Channel, CounterpartyCountry);
}
