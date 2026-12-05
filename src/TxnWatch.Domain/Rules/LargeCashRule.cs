using System.Globalization;

namespace TxnWatch.Domain.Rules;

/// <summary>A single cash transaction (deposit or withdrawal) at or above $10,000.00.</summary>
public sealed class LargeCashRule : IRule
{
    public string RuleId => RuleIds.LargeCash;

    public TimeSpan LookBack => TimeSpan.Zero;

    public Alert? Evaluate(Transaction current, IReadOnlyList<Transaction> history)
    {
        ArgumentNullException.ThrowIfNull(current);

        if (!current.IsCash || current.Amount < AmlThresholds.LargeCashMinimum)
        {
            return null;
        }

        var reason = string.Create(CultureInfo.InvariantCulture,
            $"{current.Type} of {current.Amount:0.00} {current.Currency} is at or above the large-cash threshold of {AmlThresholds.LargeCashMinimum:0.00}.");
        return new Alert(current.TransactionId, current.AccountId, RuleId, reason, []);
    }
}
