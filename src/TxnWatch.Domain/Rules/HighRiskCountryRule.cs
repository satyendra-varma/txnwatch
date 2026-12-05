using System.Collections.Frozen;

namespace TxnWatch.Domain.Rules;

/// <summary>
/// The counterparty is in a configured high-risk jurisdiction. The list is configuration (in production,
/// a governed and versioned reference list), not code.
/// </summary>
public sealed class HighRiskCountryRule : IRule
{
    private readonly FrozenSet<string> countries;

    public HighRiskCountryRule(IEnumerable<string> highRiskCountries)
    {
        ArgumentNullException.ThrowIfNull(highRiskCountries);

        var list = highRiskCountries.ToList();
        if (list.Count == 0)
        {
            throw new ArgumentException("At least one high-risk country is required.", nameof(highRiskCountries));
        }

        var invalid = list.Where(c => c is null || c.Length != 2 || !c.All(char.IsAsciiLetterUpper)).ToList();
        if (invalid.Count > 0)
        {
            throw new ArgumentException(
                $"High-risk countries must be ISO 3166-1 alpha-2 codes in upper case; got: {string.Join(", ", invalid)}.",
                nameof(highRiskCountries));
        }

        countries = list.ToFrozenSet(StringComparer.Ordinal);
    }

    public string RuleId => RuleIds.HighRiskCountry;

    public TimeSpan LookBack => TimeSpan.Zero;

    public IReadOnlySet<string> Countries => countries;

    public Alert? Evaluate(Transaction current, IReadOnlyList<Transaction> history)
    {
        ArgumentNullException.ThrowIfNull(current);

        return countries.Contains(current.CounterpartyCountry)
            ? new Alert(current.TransactionId, current.AccountId, RuleId,
                $"{current.Type} with a counterparty in {current.CounterpartyCountry}, which is on the high-risk list.", [])
            : null;
    }
}
