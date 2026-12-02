using TxnWatch.Domain;
using TxnWatch.Domain.Rules;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Rules;

public class LargeCashRuleTests
{
    private readonly LargeCashRule rule = new();

    [Fact]
    public void Evaluate_CashDepositOfExactly10000_Fires()
    {
        var tx = Samples.Tx(10_000.00m, TransactionType.CashDeposit);

        var alert = rule.Evaluate(tx, []);

        Assert.NotNull(alert);
    }

    [Fact]
    public void Evaluate_CashDepositOf9999_99_DoesNotFire()
    {
        Assert.Null(rule.Evaluate(Samples.Tx(9_999.99m, TransactionType.CashDeposit), []));
    }

    [Fact]
    public void Evaluate_CashWithdrawalOfExactly10000_Fires()
    {
        Assert.NotNull(rule.Evaluate(Samples.Tx(10_000.00m, TransactionType.CashWithdrawal), []));
    }

    [Fact]
    public void Evaluate_CashWithdrawalOf9999_99_DoesNotFire()
    {
        Assert.Null(rule.Evaluate(Samples.Tx(9_999.99m, TransactionType.CashWithdrawal), []));
    }

    [Theory]
    [InlineData(TransactionType.Wire)]
    [InlineData(TransactionType.CardPayment)]
    [InlineData(TransactionType.Transfer)]
    public void Evaluate_NonCashTransactionOf50000_DoesNotFire(TransactionType type)
    {
        Assert.Null(rule.Evaluate(Samples.Tx(50_000.00m, type), []));
    }

    [Fact]
    public void Evaluate_Fires_AlertCarriesTransactionAccountRuleAndReason()
    {
        var tx = Samples.Tx(12_500.00m, TransactionType.CashDeposit, account: "ACC-000042");

        var alert = rule.Evaluate(tx, []);

        Assert.NotNull(alert);
        Assert.Equal(tx.TransactionId, alert.TransactionId);
        Assert.Equal("ACC-000042", alert.AccountId);
        Assert.Equal("large-cash", alert.RuleId);
        Assert.False(string.IsNullOrWhiteSpace(alert.Reason));
        Assert.Empty(alert.RelatedTransactionIds);
    }

    [Fact]
    public void RuleIdAndLookBack_AreStable()
    {
        Assert.Equal("large-cash", rule.RuleId);
        Assert.Equal(RuleIds.LargeCash, rule.RuleId);
        Assert.Equal(TimeSpan.Zero, rule.LookBack);
    }
}
