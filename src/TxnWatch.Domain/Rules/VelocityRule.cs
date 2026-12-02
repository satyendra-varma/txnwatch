using System.Globalization;

namespace TxnWatch.Domain.Rules;

/// <summary>
/// Too many transactions of any kind on one account in a short time: fires when the transactions in
/// [current − 10 min, current], current included and both ends inclusive, number more than 10.
/// </summary>
public sealed class VelocityRule : IRule
{
    public string RuleId => RuleIds.Velocity;

    public TimeSpan LookBack => AmlThresholds.VelocityWindow;

    public Alert? Evaluate(Transaction current, IReadOnlyList<Transaction> history)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(history);

        var windowStart = current.OccurredAt - LookBack;
        var earlier = history
            .Where(t => t.OccurredAt >= windowStart && t.OccurredAt <= current.OccurredAt)
            .OrderBy(t => t.OccurredAt)
            .ToList();

        var count = earlier.Count + 1;
        if (count <= AmlThresholds.VelocityMaximumTransactions)
        {
            return null;
        }

        var reason = string.Create(CultureInfo.InvariantCulture,
            $"{count} transactions within {LookBack.TotalMinutes:0} min; the limit is {AmlThresholds.VelocityMaximumTransactions}.");
        return new Alert(current.TransactionId, current.AccountId, RuleId, reason, [.. earlier.Select(t => t.TransactionId)]);
    }
}
