using TxnWatch.Domain;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Rules;

/// <summary>Sanity checks on the oracle itself, so the scenario tests can trust it.</summary>
public class ReferenceAmlRulesTests
{
    private static readonly DateTimeOffset T0 = TestClock.Fixed.GetUtcNow();

    private static HashSet<AmlRule> Run(params Transaction[] txs) => ReferenceAmlRules.Evaluate(txs, Samples.HighRisk);

    [Fact]
    public void Evaluate_CashAtTenThousand_FiresLargeCash() =>
        Assert.Equal([AmlRule.LargeCash], Run(Samples.Tx(10_000.00m, TransactionType.CashWithdrawal)));

    [Fact]
    public void Evaluate_CashOneCentUnder_FiresNothing() =>
        Assert.Empty(Run(Samples.Tx(9_999.99m, TransactionType.CashDeposit)));

    [Fact]
    public void Evaluate_NonCashTenThousand_FiresNothing() =>
        Assert.Empty(Run(Samples.Tx(10_000.00m, TransactionType.Wire)));

    [Fact]
    public void Evaluate_ThreeInBandDepositsWithin24h_FiresStructuring()
    {
        var set = Run(
            Samples.Tx(8_000.00m, TransactionType.CashDeposit, at: T0),
            Samples.Tx(9_000.00m, TransactionType.CashDeposit, at: T0.AddHours(12)),
            Samples.Tx(9_999.99m, TransactionType.CashDeposit, at: T0.AddHours(24)));
        Assert.Equal([AmlRule.Structuring], set);
    }

    [Fact]
    public void Evaluate_ThreeDepositsSpreadOver25h_FiresNothing()
    {
        var set = Run(
            Samples.Tx(8_000.00m, TransactionType.CashDeposit, at: T0),
            Samples.Tx(9_000.00m, TransactionType.CashDeposit, at: T0.AddHours(12)),
            Samples.Tx(9_000.00m, TransactionType.CashDeposit, at: T0.AddHours(25)));
        Assert.Empty(set);
    }

    [Fact]
    public void Evaluate_TwoInBandDeposits_FiresNothing()
    {
        var set = Run(
            Samples.Tx(8_000.00m, TransactionType.CashDeposit, at: T0),
            Samples.Tx(9_000.00m, TransactionType.CashDeposit, at: T0.AddHours(1)));
        Assert.Empty(set);
    }

    [Fact]
    public void Evaluate_DepositsBelowBandOrAtCeiling_DoNotCountTowardStructuring()
    {
        var set = Run(
            Samples.Tx(7_999.99m, TransactionType.CashDeposit, at: T0),
            Samples.Tx(9_000.00m, TransactionType.CashDeposit, at: T0.AddHours(1)),
            Samples.Tx(9_500.00m, TransactionType.CashDeposit, at: T0.AddHours(2)));
        Assert.Empty(set);
    }

    [Fact]
    public void Evaluate_DepositsOnDifferentAccounts_DoNotCombine()
    {
        var set = Run(
            Samples.Tx(9_000.00m, TransactionType.CashDeposit, account: "A", at: T0),
            Samples.Tx(9_000.00m, TransactionType.CashDeposit, account: "B", at: T0.AddHours(1)),
            Samples.Tx(9_000.00m, TransactionType.CashDeposit, account: "C", at: T0.AddHours(2)));
        Assert.Empty(set);
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(11, true)]
    public void Evaluate_BurstWithinTenMinutes_FiresOnlyAboveTen(int count, bool expected)
    {
        var txs = Enumerable.Range(0, count).Select(i => Samples.Tx(at: T0.AddSeconds(i * 30))).ToArray();
        Assert.Equal(expected, Run(txs).Contains(AmlRule.Velocity));
    }

    [Fact]
    public void Evaluate_ElevenTransactionsSpreadOverEleven_Minutes_FiresNothing()
    {
        var txs = Enumerable.Range(0, 11).Select(i => Samples.Tx(at: T0.AddSeconds(i * 66))).ToArray();
        Assert.Empty(Run(txs));
    }

    [Fact]
    public void Evaluate_ListedCountry_FiresHighRisk() =>
        Assert.Equal([AmlRule.HighRiskCountry], Run(Samples.Tx(country: "IR")));

    [Fact]
    public void Evaluate_UnlistedCountry_FiresNothing() =>
        Assert.Empty(Run(Samples.Tx(country: "US")));
}
