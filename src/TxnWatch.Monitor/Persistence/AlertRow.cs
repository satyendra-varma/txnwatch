using TxnWatch.Domain.Rules;

namespace TxnWatch.Monitor.Persistence;

/// <summary>
/// One alert: one rule fired on one transaction. UNIQUE (transaction_id, rule_id) is the database's own
/// guarantee of "one alert per rule per transaction", behind the inbox gate.
/// </summary>
internal sealed class AlertRow
{
    /// <summary>UUIDv7: time-ordered, so new alerts append to the primary-key index.</summary>
    public required Guid Id { get; init; }

    public required Guid TransactionId { get; init; }

    public required string AccountId { get; init; }

    public required string RuleId { get; init; }

    public required string Reason { get; init; }

    /// <summary>The other transactions that made the rule fire (PostgreSQL uuid[]).</summary>
    public required IReadOnlyList<Guid> RelatedTransactionIds { get; init; }

    public AlertStatus Status { get; set; } = AlertStatus.Open;

    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Set by an analyst workflow (M4's API). Nothing in M2 closes alerts.</summary>
    public DateTimeOffset? ClosedAt { get; set; }

    public string? ClosedBy { get; set; }

    /// <summary>The TraceId of the transaction that raised it: paste it into Splunk to see the journey. Null before M3.</summary>
    public string? TraceId { get; init; }

    public static AlertRow From(Alert alert, DateTimeOffset createdAt, string? traceId)
    {
        ArgumentNullException.ThrowIfNull(alert);

        return new AlertRow
        {
            Id = Guid.CreateVersion7(createdAt),
            TransactionId = alert.TransactionId,
            AccountId = alert.AccountId,
            RuleId = alert.RuleId,
            Reason = alert.Reason,
            RelatedTransactionIds = [.. alert.RelatedTransactionIds],
            Status = AlertStatus.Open,
            CreatedAt = createdAt,
            TraceId = traceId,
        };
    }
}
