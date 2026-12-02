using TxnWatch.Domain;
using TxnWatch.Domain.Rules;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Rules;

public class StructuringRuleTests
{
    private static readonly DateTimeOffset Now = TestClock.Fixed.GetUtcNow();

    private readonly StructuringRule rule = new();

    private static Transaction Deposit(decimal amount, TimeSpan before, string account = "ACC-000001") =>
        Samples.Tx(amount, TransactionType.CashDeposit, account: account, at: Now - before);

    [Theory]
    [InlineData("7999.99", false)]
    [InlineData("8000.00", true)]
    [InlineData("9999.99", true)]
    [InlineData("10000.00", false)]
    public void Evaluate_ThirdDepositAtBandEdge_FiresOnlyInsideTheBand(string amount, bool fires)
    {
        var history = new[] { Deposit(9_000.00m, TimeSpan.FromHours(2)), Deposit(9_000.00m, TimeSpan.FromHours(1)) };
        var current = Deposit(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), TimeSpan.Zero);

        var alert = rule.Evaluate(current, history);

        Assert.Equal(fires, alert is not null);
    }

    [Fact]
    public void Evaluate_ThreeInBandDepositsWithin24Hours_FiresOnTheThird()
    {
        var first = Deposit(9_000.00m, TimeSpan.FromHours(5));
        var second = Deposit(8_500.00m, TimeSpan.FromHours(2));
        var third = Deposit(9_500.00m, TimeSpan.Zero);

        var alert = rule.Evaluate(third, [first, second]);

        Assert.NotNull(alert);
        Assert.Equal(third.TransactionId, alert.TransactionId);
        Assert.Equal(third.AccountId, alert.AccountId);
        Assert.Equal("structuring", alert.RuleId);
        Assert.False(string.IsNullOrWhiteSpace(alert.Reason));
    }

    [Fact]
    public void Evaluate_OnlyTwoInBandDeposits_DoesNotFire()
    {
        var history = new[] { Deposit(9_000.00m, TimeSpan.FromHours(2)) };

        Assert.Null(rule.Evaluate(Deposit(9_000.00m, TimeSpan.Zero), history));
    }

    [Fact]
    public void Evaluate_EarliestDepositExactly24HoursBefore_CountsInclusive()
    {
        var history = new[] { Deposit(9_000.00m, TimeSpan.FromHours(24)), Deposit(9_000.00m, TimeSpan.FromHours(1)) };

        Assert.NotNull(rule.Evaluate(Deposit(9_000.00m, TimeSpan.Zero), history));
    }

    [Fact]
    public void Evaluate_EarliestDeposit24HoursPlusOneTickBefore_DoesNotCount()
    {
        var history = new[] { Deposit(9_000.00m, TimeSpan.FromHours(24) + TimeSpan.FromTicks(1)), Deposit(9_000.00m, TimeSpan.FromHours(1)) };

        Assert.Null(rule.Evaluate(Deposit(9_000.00m, TimeSpan.Zero), history));
    }

    [Fact]
    public void Evaluate_InBandWithdrawals_DoNotCount()
    {
        var history = new[]
        {
            Samples.Tx(9_000.00m, TransactionType.CashWithdrawal, at: Now - TimeSpan.FromHours(2)),
            Samples.Tx(9_000.00m, TransactionType.CashWithdrawal, at: Now - TimeSpan.FromHours(1)),
        };

        Assert.Null(rule.Evaluate(Deposit(9_000.00m, TimeSpan.Zero), history));
    }

    [Fact]
    public void Evaluate_CurrentIsOutOfBandWithThreeEarlierInBandDeposits_DoesNotFire()
    {
        var history = new[]
        {
            Deposit(9_000.00m, TimeSpan.FromHours(3)),
            Deposit(9_000.00m, TimeSpan.FromHours(2)),
            Deposit(9_000.00m, TimeSpan.FromHours(1)),
        };

        Assert.Null(rule.Evaluate(Deposit(7_999.99m, TimeSpan.Zero), history));
        Assert.Null(rule.Evaluate(Samples.Tx(9_000.00m, TransactionType.CashWithdrawal, at: Now), history));
    }

    [Fact]
    public void Evaluate_FourthInBandDeposit_FiresAgain()
    {
        var d1 = Deposit(9_000.00m, TimeSpan.FromHours(3));
        var d2 = Deposit(9_000.00m, TimeSpan.FromHours(2));
        var d3 = Deposit(9_000.00m, TimeSpan.FromHours(1));
        var d4 = Deposit(9_000.00m, TimeSpan.Zero);

        Assert.NotNull(rule.Evaluate(d3, [d1, d2]));
        Assert.NotNull(rule.Evaluate(d4, [d1, d2, d3]));
    }

    [Fact]
    public void Evaluate_Fires_RelatedTransactionIdsAreTheEarlierInBandDepositsOldestFirst()
    {
        var oldest = Deposit(9_000.00m, TimeSpan.FromHours(6));
        var noise = Samples.Tx(100.00m, TransactionType.CardPayment, at: Now - TimeSpan.FromHours(4));
        var middle = Deposit(8_200.00m, TimeSpan.FromHours(3));
        var current = Deposit(9_900.00m, TimeSpan.Zero);

        // Supplied newest first on purpose: the rule must order by OccurredAt, not by input order.
        var alert = rule.Evaluate(current, [middle, noise, oldest]);

        Assert.NotNull(alert);
        Assert.Equal([oldest.TransactionId, middle.TransactionId], alert.RelatedTransactionIds);
    }

    [Fact]
    public void Evaluate_HistoryAfterTheCurrentOccurredAt_IsIgnored()
    {
        var history = new[]
        {
            Deposit(9_000.00m, TimeSpan.FromHours(1)),
            Deposit(9_000.00m, -TimeSpan.FromMinutes(1)),
            Deposit(9_000.00m, -TimeSpan.FromHours(2)),
        };

        Assert.Null(rule.Evaluate(Deposit(9_000.00m, TimeSpan.Zero), history));
    }

    [Fact]
    public void Evaluate_WiderHistoryThanTheWindow_DoesNotChangeTheResult()
    {
        var inWindow = new[] { Deposit(9_000.00m, TimeSpan.FromHours(2)), Deposit(9_000.00m, TimeSpan.FromHours(1)) };
        var older = new[] { Deposit(9_000.00m, TimeSpan.FromHours(30)), Deposit(9_000.00m, TimeSpan.FromHours(48)) };
        var current = Deposit(9_000.00m, TimeSpan.Zero);

        var narrow = rule.Evaluate(current, inWindow);
        var wide = rule.Evaluate(current, [.. older, .. inWindow]);

        Assert.NotNull(narrow);
        Assert.NotNull(wide);
        Assert.Equal(narrow.RelatedTransactionIds, wide.RelatedTransactionIds);

        Assert.Null(rule.Evaluate(current, [inWindow[0]]));
        Assert.Null(rule.Evaluate(current, [inWindow[0], .. older]));
    }

    [Fact]
    public void RuleIdAndLookBack_AreStable()
    {
        Assert.Equal("structuring", rule.RuleId);
        Assert.Equal(RuleIds.Structuring, rule.RuleId);
        Assert.Equal(TimeSpan.FromHours(24), rule.LookBack);
    }
}
