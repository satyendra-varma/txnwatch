namespace TxnWatch.Domain.Rules;

/// <summary>
/// One rule fired on one transaction. The triggering transaction is the alert's identity together with
/// the rule: a transaction raises at most one alert per rule ("one alert per triggering transaction").
/// Grouping alerts into investigation cases is a later concern, not the rule's.
/// </summary>
/// <param name="RelatedTransactionIds">
/// The other transactions that made the rule fire (the earlier deposits for structuring, the other
/// transactions in the window for velocity), oldest first. Empty for single-transaction rules.
/// </param>
public sealed record Alert(
    Guid TransactionId,
    string AccountId,
    string RuleId,
    string Reason,
    IReadOnlyList<Guid> RelatedTransactionIds);

/// <summary>Alert lifecycle. Every alert starts Open; an analyst closes it (M4's API).</summary>
public enum AlertStatus
{
    Open,
    Closed,
}

/// <summary>What the reviewer decided when closing an alert. Stored by name, like <see cref="AlertStatus"/>.</summary>
public enum AlertOutcome
{
    /// <summary>Looked into and found to be legitimate activity: nothing to report.</summary>
    FalsePositive,

    /// <summary>Suspicious enough to hand on (a case, a suspicious transaction report): the alert's own work is done.</summary>
    Escalated,
}
