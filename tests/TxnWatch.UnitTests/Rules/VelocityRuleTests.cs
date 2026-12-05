using TxnWatch.Domain;
using TxnWatch.Domain.Rules;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Rules;

public class VelocityRuleTests
{
    private static readonly DateTimeOffset Now = TestClock.Fixed.GetUtcNow();

    private readonly VelocityRule rule = new();

    private static Transaction At(TimeSpan before, TransactionType type = TransactionType.CardPayment) =>
        Samples.Tx(100.00m, type, at: Now - before);

    /// <summary>Earlier transactions spread over the last <paramref name="minutes"/> minutes, strictly before now.</summary>
    private static List<Transaction> Earlier(int count, int minutes = 9) =>
        Enumerable.Range(1, count).Select(i => At(TimeSpan.FromSeconds(minutes * 60.0 * i / (count + 1)))).ToList();

    [Fact]
    public void Evaluate_TenTransactionsInTenMinutes_DoesNotFire()
    {
        Assert.Null(rule.Evaluate(At(TimeSpan.Zero), Earlier(9)));
    }

    [Fact]
    public void Evaluate_ElevenTransactionsInTenMinutes_Fires()
    {
        var current = At(TimeSpan.Zero);

        var alert = rule.Evaluate(current, Earlier(10));

        Assert.NotNull(alert);
        Assert.Equal(current.TransactionId, alert.TransactionId);
        Assert.Equal(current.AccountId, alert.AccountId);
        Assert.Equal("velocity", alert.RuleId);
        Assert.False(string.IsNullOrWhiteSpace(alert.Reason));
        Assert.Equal(10, alert.RelatedTransactionIds.Count);
    }

    [Fact]
    public void Evaluate_FirstTransactionExactly10MinutesBefore_CountsInclusive()
    {
        var history = Earlier(9);
        history.Add(At(TimeSpan.FromMinutes(10)));

        Assert.NotNull(rule.Evaluate(At(TimeSpan.Zero), history));
    }

    [Fact]
    public void Evaluate_FirstTransaction10MinutesPlusOneTickBefore_DoesNotCount()
    {
        var history = Earlier(9);
        history.Add(At(TimeSpan.FromMinutes(10) + TimeSpan.FromTicks(1)));

        Assert.Null(rule.Evaluate(At(TimeSpan.Zero), history));
    }

    [Fact]
    public void Evaluate_TwelfthTransaction_FiresAgain()
    {
        var history = Earlier(10);
        var eleventh = At(TimeSpan.Zero);
        Assert.NotNull(rule.Evaluate(eleventh, history));

        var twelfth = Samples.Tx(100.00m, at: Now + TimeSpan.FromSeconds(1));
        var alert = rule.Evaluate(twelfth, [.. history, eleventh]);

        Assert.NotNull(alert);
        Assert.Equal(11, alert.RelatedTransactionIds.Count);
    }

    [Fact]
    public void Evaluate_AnyTransactionTypeCounts()
    {
        TransactionType[] types = [TransactionType.CashDeposit, TransactionType.CashWithdrawal, TransactionType.Wire, TransactionType.CardPayment, TransactionType.Transfer];
        var history = Enumerable.Range(1, 10).Select(i => At(TimeSpan.FromMinutes(i * 0.9), types[i % types.Length])).ToList();

        Assert.NotNull(rule.Evaluate(At(TimeSpan.Zero, TransactionType.Wire), history));
    }

    [Fact]
    public void Evaluate_HistoryAfterTheCurrentOccurredAt_IsIgnored()
    {
        var history = Earlier(9);
        history.Add(Samples.Tx(100.00m, at: Now + TimeSpan.FromSeconds(30)));

        Assert.Null(rule.Evaluate(At(TimeSpan.Zero), history));
    }

    [Fact]
    public void Evaluate_WiderHistoryThanTheWindow_DoesNotChangeTheResult()
    {
        var current = At(TimeSpan.Zero);
        var older = Enumerable.Range(1, 20).Select(i => At(TimeSpan.FromMinutes(11 + i))).ToList();

        Assert.Null(rule.Evaluate(current, [.. Earlier(9), .. older]));
        Assert.NotNull(rule.Evaluate(current, [.. Earlier(10), .. older]));
    }

    [Fact]
    public void RuleIdAndLookBack_AreStable()
    {
        Assert.Equal("velocity", rule.RuleId);
        Assert.Equal(RuleIds.Velocity, rule.RuleId);
        Assert.Equal(TimeSpan.FromMinutes(10), rule.LookBack);
    }
}
