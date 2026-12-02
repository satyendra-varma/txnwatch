namespace TxnWatch.Domain.Rules;

/// <summary>
/// One AML rule, evaluated for one transaction at a time against that account's earlier transactions.
/// Pure: no database, no Kafka, no clock. Everything it needs is in the arguments.
/// </summary>
public interface IRule
{
    /// <summary>Stable id stored with every alert (see <see cref="RuleIds"/>).</summary>
    string RuleId { get; }

    /// <summary>
    /// How far back in event time this rule looks. Zero for rules that judge one transaction on its own.
    /// The engine queries history for the largest look-back of all its rules.
    /// </summary>
    TimeSpan LookBack { get; }

    /// <summary>
    /// The alert this transaction raises, or null. <paramref name="history"/> is the same account's other
    /// transactions; it may cover more time than <see cref="LookBack"/>, and the rule filters it to its own window.
    /// </summary>
    Alert? Evaluate(Transaction current, IReadOnlyList<Transaction> history);
}
