using TxnWatch.Domain;

namespace TxnWatch.UnitTests.Rules;

public enum AmlRule
{
    LargeCash,
    Structuring,
    Velocity,
    HighRiskCountry,
}

/// <summary>
/// Independent, test-only oracle for the four AML rules. All numbers are literals on purpose and
/// AmlThresholds is NOT referenced: if someone edits a production threshold, these tests must
/// disagree with the generator instead of silently moving together.
/// </summary>
public static class ReferenceAmlRules
{
    public static HashSet<AmlRule> Evaluate(IEnumerable<Transaction> transactions, IReadOnlyCollection<string> highRiskCountries)
    {
        var all = transactions.ToList();
        var fired = new HashSet<AmlRule>();

        if (all.Any(t => t.IsCash && t.Amount >= 10_000.00m))
        {
            fired.Add(AmlRule.LargeCash);
        }

        if (all.Any(t => highRiskCountries.Contains(t.CounterpartyCountry)))
        {
            fired.Add(AmlRule.HighRiskCountry);
        }

        foreach (var account in all.GroupBy(t => t.AccountId))
        {
            var structuring = account
                .Where(t => t.Type == TransactionType.CashDeposit && t.Amount >= 8_000.00m && t.Amount < 10_000.00m)
                .Select(t => t.OccurredAt)
                .Order()
                .ToList();
            if (HasWindow(structuring, 3, TimeSpan.FromHours(24)))
            {
                fired.Add(AmlRule.Structuring);
            }

            var all10 = account.Select(t => t.OccurredAt).Order().ToList();
            if (HasWindow(all10, 11, TimeSpan.FromMinutes(10)))
            {
                fired.Add(AmlRule.Velocity);
            }
        }

        return fired;
    }

    /// <summary>True when some <paramref name="count"/> consecutive sorted timestamps fit within <paramref name="window"/>.</summary>
    private static bool HasWindow(List<DateTimeOffset> sorted, int count, TimeSpan window)
    {
        for (var i = 0; i + count - 1 < sorted.Count; i++)
        {
            if (sorted[i + count - 1] - sorted[i] <= window)
            {
                return true;
            }
        }

        return false;
    }
}
