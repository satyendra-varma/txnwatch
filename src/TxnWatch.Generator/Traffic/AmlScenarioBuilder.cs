using TxnWatch.Contracts;
using TxnWatch.Domain;

namespace TxnWatch.Generator.Traffic;

/// <summary>
/// Builds each AML pattern and its near-miss. Every scenario is designed to fire exactly one rule
/// (or, for a near-miss, none): velocity uses small card payments, high-risk uses a wire (not cash),
/// structuring stays under the large-cash threshold.
/// </summary>
internal sealed class AmlScenarioBuilder
{
    /// <summary>Spacing of the velocity burst: 11 payments span 5 minutes, 10 span 4.5, both well inside 10.</summary>
    public static readonly TimeSpan VelocitySpacing = TimeSpan.FromSeconds(30);

    /// <summary>Structuring deposits are sent now but dated within this many hours ago, inside the 24h window.</summary>
    public const int StructuringSpreadHours = 20;

    private readonly Random random;
    private readonly TimeProvider time;
    private readonly string currency;
    private readonly IReadOnlyList<string> highRiskCountries;
    private readonly IReadOnlyList<string> nonListedForeignCountries;

    public AmlScenarioBuilder(Random random, TimeProvider time, IEnumerable<string> highRiskCountries, string currency)
    {
        ArgumentNullException.ThrowIfNull(random);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(highRiskCountries);

        this.random = random;
        this.time = time;
        this.currency = currency;
        this.highRiskCountries = [.. highRiskCountries];
        nonListedForeignCountries = [.. CountryPool.Foreign.Except(this.highRiskCountries, StringComparer.Ordinal)];

        if (this.highRiskCountries.Count == 0 || nonListedForeignCountries.Count == 0)
        {
            throw new ArgumentException("Need at least one high-risk country and one foreign country that is not on the list.", nameof(highRiskCountries));
        }
    }

    /// <summary>One cash deposit of exactly $10,000.00: the boundary itself, which is inclusive.</summary>
    public ScenarioBatch LargeCash(string accountId) =>
        Single(ScenarioNames.LargeCash, accountId, AmlThresholds.LargeCashMinimum);

    /// <summary>One cash deposit of $9,999.99: one cent under.</summary>
    public ScenarioBatch LargeCashNearMiss(string accountId) =>
        Single(ScenarioNames.LargeCashNearMiss, accountId, AmlThresholds.LargeCashMinimum - 0.01m);

    /// <summary>Three in-band cash deposits, dated over the past hours.</summary>
    public ScenarioBatch Structuring(string accountId) =>
        StructuringDeposits(ScenarioNames.Structuring, accountId, AmlThresholds.StructuringMinimumDeposits);

    /// <summary>Two in-band cash deposits: one short of the rule.</summary>
    public ScenarioBatch StructuringNearMiss(string accountId) =>
        StructuringDeposits(ScenarioNames.StructuringNearMiss, accountId, AmlThresholds.StructuringMinimumDeposits - 1);

    /// <summary>Eleven card payments within five minutes.</summary>
    public ScenarioBatch Velocity(string accountId) =>
        Burst(ScenarioNames.Velocity, accountId, AmlThresholds.VelocityMaximumTransactions + 1);

    /// <summary>Exactly ten card payments: the most the rule allows.</summary>
    public ScenarioBatch VelocityNearMiss(string accountId) =>
        Burst(ScenarioNames.VelocityNearMiss, accountId, AmlThresholds.VelocityMaximumTransactions);

    /// <summary>One wire to a country on the configured list.</summary>
    public ScenarioBatch HighRiskCountry(string accountId) =>
        WireTo(ScenarioNames.HighRiskCountry, accountId, random.NextItem(highRiskCountries));

    /// <summary>The same kind of wire, to a foreign country that is not on the list.</summary>
    public ScenarioBatch HighRiskCountryNearMiss(string accountId) =>
        WireTo(ScenarioNames.HighRiskCountryNearMiss, accountId, random.NextItem(nonListedForeignCountries));

    private ScenarioBatch Single(string scenario, string accountId, decimal amount)
    {
        var tx = New(accountId, time.GetUtcNow(), amount, TransactionType.CashDeposit, Channel.Branch, CountryPool.Home);
        return new ScenarioBatch(scenario, accountId, [tx]);
    }

    private ScenarioBatch StructuringDeposits(string scenario, string accountId, int count)
    {
        var now = time.GetUtcNow();

        // Distinct minutes-ago values between 15 minutes and 20 hours, oldest first.
        var minutesAgo = new SortedSet<int>(Comparer<int>.Create((a, b) => b.CompareTo(a)));
        while (minutesAgo.Count < count)
        {
            minutesAgo.Add(random.Next(15, (StructuringSpreadHours * 60) + 1));
        }

        var floor = (int)AmlThresholds.StructuringBandFloor;
        var highestWholeDollarInBand = (int)AmlThresholds.StructuringBandCeiling - 1;

        var deposits = minutesAgo
            .Select(m => New(
                accountId,
                now.AddMinutes(-m),
                random.NextWholeDollars(floor, highestWholeDollarInBand),
                TransactionType.CashDeposit,
                Channel.Branch,
                CountryPool.Home))
            .ToList();

        return new ScenarioBatch(scenario, accountId, deposits);
    }

    private ScenarioBatch Burst(string scenario, string accountId, int count)
    {
        var now = time.GetUtcNow();
        var payments = Enumerable.Range(0, count)
            .Select(i => New(
                accountId,
                now - (VelocitySpacing * (count - 1 - i)),
                random.NextMoney(5.00m, 150.00m),
                TransactionType.CardPayment,
                Channel.Online,
                CountryPool.Home))
            .ToList();

        return new ScenarioBatch(scenario, accountId, payments);
    }

    private ScenarioBatch WireTo(string scenario, string accountId, string country)
    {
        var tx = New(accountId, time.GetUtcNow(), random.NextMoney(5_000.00m, 49_999.99m), TransactionType.Wire, Channel.Online, country);
        return new ScenarioBatch(scenario, accountId, [tx]);
    }

    private Transaction New(string accountId, DateTimeOffset occurredAt, decimal amount, TransactionType type, Channel channel, string country) =>
        new(Guid.CreateVersion7(time.GetUtcNow()), accountId, occurredAt, amount, currency, type, channel, country);
}
