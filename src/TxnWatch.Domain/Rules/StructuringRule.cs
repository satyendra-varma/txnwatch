using System.Globalization;

namespace TxnWatch.Domain.Rules;

/// <summary>
/// Several cash deposits just under the large-cash threshold, on one account within 24 hours of event time:
/// fires when the current transaction is an in-band deposit ($8,000.00 up to, not including, $10,000.00)
/// and the in-band deposits in [current − 24 h, current], current included, number at least 3.
/// </summary>
public sealed class StructuringRule : IRule
{
    public string RuleId => RuleIds.Structuring;

    public TimeSpan LookBack => AmlThresholds.StructuringWindow;

    public Alert? Evaluate(Transaction current, IReadOnlyList<Transaction> history)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(history);

        if (!IsInBandDeposit(current))
        {
            return null;
        }

        var windowStart = current.OccurredAt - LookBack;
        var earlier = history
            .Where(t => IsInBandDeposit(t) && t.OccurredAt >= windowStart && t.OccurredAt <= current.OccurredAt)
            .OrderBy(t => t.OccurredAt)
            .ToList();

        var count = earlier.Count + 1;
        if (count < AmlThresholds.StructuringMinimumDeposits)
        {
            return null;
        }

        var total = earlier.Sum(t => t.Amount) + current.Amount;
        var reason = string.Create(CultureInfo.InvariantCulture,
            $"{count} cash deposits between {AmlThresholds.StructuringBandFloor:0.00} and {AmlThresholds.StructuringBandCeiling:0.00} within {LookBack.TotalHours:0} h, totalling {total:0.00} {current.Currency}.");
        return new Alert(current.TransactionId, current.AccountId, RuleId, reason, [.. earlier.Select(t => t.TransactionId)]);
    }

    private static bool IsInBandDeposit(Transaction t) =>
        t.Type == TransactionType.CashDeposit
        && t.Amount >= AmlThresholds.StructuringBandFloor
        && t.Amount < AmlThresholds.StructuringBandCeiling;
}
