namespace TxnWatch.Domain.Rules;

/// <summary>
/// Runs every rule on one transaction. The caller supplies the account's history for
/// <see cref="MaxLookBack"/>; the engine checks that history is what the rules assume, so the
/// no-double-count invariant lives in the domain and not in a SQL WHERE clause.
/// </summary>
public sealed class AmlRuleEngine
{
    public AmlRuleEngine(IEnumerable<IRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);

        Rules = [.. rules];
        if (Rules.Count == 0)
        {
            throw new ArgumentException("At least one rule is required.", nameof(rules));
        }

        var duplicate = Rules.GroupBy(r => r.RuleId, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new ArgumentException($"Rule id '{duplicate.Key}' is registered more than once.", nameof(rules));
        }

        MaxLookBack = Rules.Max(r => r.LookBack);
    }

    public IReadOnlyList<IRule> Rules { get; }

    /// <summary>The widest window any rule looks at (24 h today). The history query covers this much.</summary>
    public TimeSpan MaxLookBack { get; }

    /// <summary>The four M2 rules with the thresholds in <see cref="AmlThresholds"/>.</summary>
    public static AmlRuleEngine CreateDefault(IEnumerable<string> highRiskCountries) =>
        new([new LargeCashRule(), new StructuringRule(), new VelocityRule(), new HighRiskCountryRule(highRiskCountries)]);

    /// <summary>
    /// 0 to <see cref="Rules"/>.Count alerts, at most one per rule, all for <paramref name="current"/>.
    /// </summary>
    /// <param name="history">
    /// The same account's other transactions. Must not contain <paramref name="current"/> itself (it would be
    /// counted twice) or another account's transactions (accounts never combine).
    /// </param>
    public IReadOnlyList<Alert> Evaluate(Transaction current, IReadOnlyList<Transaction> history)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(history);

        foreach (var t in history)
        {
            if (t.TransactionId == current.TransactionId)
            {
                throw new ArgumentException(
                    $"History contains the transaction being evaluated ({current.TransactionId}); it would be counted twice.", nameof(history));
            }

            if (!string.Equals(t.AccountId, current.AccountId, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"History for account {current.AccountId} contains a transaction of account {t.AccountId}.", nameof(history));
            }
        }

        var alerts = new List<Alert>(Rules.Count);
        foreach (var rule in Rules)
        {
            if (rule.Evaluate(current, history) is { } alert)
            {
                alerts.Add(alert);
            }
        }

        return alerts;
    }
}
