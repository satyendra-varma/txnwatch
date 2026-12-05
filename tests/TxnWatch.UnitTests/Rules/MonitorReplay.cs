using TxnWatch.Domain;
using TxnWatch.Domain.Rules;

namespace TxnWatch.UnitTests.Rules;

/// <summary>An alert together with the transaction it fired on.</summary>
public sealed record RaisedAlert(Transaction Transaction, Alert Alert);

/// <summary>
/// Replays transactions through the real <see cref="AmlRuleEngine"/> the way the monitor will: in the given
/// order, each transaction is evaluated against the already-processed transactions of its own account that
/// happened in [OccurredAt - MaxLookBack, OccurredAt] (the monitor's history query), then it is added to the
/// processed set.
/// </summary>
public static class MonitorReplay
{
    public static List<RaisedAlert> Run(AmlRuleEngine engine, IEnumerable<Transaction> transactions)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(transactions);

        var processed = new Dictionary<string, List<Transaction>>(StringComparer.Ordinal);
        var raised = new List<RaisedAlert>();

        foreach (var current in transactions)
        {
            if (!processed.TryGetValue(current.AccountId, out var own))
            {
                own = [];
                processed[current.AccountId] = own;
            }

            var from = current.OccurredAt - engine.MaxLookBack;
            var history = own
                .Where(t => t.TransactionId != current.TransactionId && t.OccurredAt >= from && t.OccurredAt <= current.OccurredAt)
                .ToList();

            raised.AddRange(engine.Evaluate(current, history).Select(a => new RaisedAlert(current, a)));
            own.Add(current);
        }

        return raised;
    }
}
