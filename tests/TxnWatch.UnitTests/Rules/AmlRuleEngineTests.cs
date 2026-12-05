using TxnWatch.Domain;
using TxnWatch.Domain.Rules;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Rules;

public class AmlRuleEngineTests
{
    private static readonly DateTimeOffset Now = TestClock.Fixed.GetUtcNow();

    private static AmlRuleEngine Engine() => AmlRuleEngine.CreateDefault(Samples.HighRisk);

    private static Transaction Tx(decimal amount, TransactionType type, TimeSpan before, string account = "ACC-000001", string country = "CA") =>
        Samples.Tx(amount, type, country, account, Now - before);

    [Fact]
    public void CreateDefault_HasTheFourRuleIds()
    {
        var ids = Engine().Rules.Select(r => r.RuleId).ToList();

        Assert.Equal(["large-cash", "structuring", "velocity", "high-risk-country"], ids);
    }

    [Fact]
    public void MaxLookBack_IsTwentyFourHours()
    {
        Assert.Equal(TimeSpan.FromHours(24), Engine().MaxLookBack);
    }

    [Fact]
    public void Constructor_NoRules_Throws()
    {
        Assert.Throws<ArgumentException>(() => new AmlRuleEngine([]));
    }

    [Fact]
    public void Constructor_DuplicateRuleIds_Throws()
    {
        Assert.Throws<ArgumentException>(() => new AmlRuleEngine([new LargeCashRule(), new LargeCashRule()]));
    }

    [Fact]
    public void Evaluate_HistoryContainsTheCurrentTransaction_Throws()
    {
        var current = Tx(100.00m, TransactionType.CardPayment, TimeSpan.Zero);

        Assert.Throws<ArgumentException>(() => Engine().Evaluate(current, [current]));
    }

    [Fact]
    public void Evaluate_HistoryOfAnotherAccount_Throws()
    {
        var current = Tx(100.00m, TransactionType.CardPayment, TimeSpan.Zero);
        var foreign = Tx(100.00m, TransactionType.CardPayment, TimeSpan.FromMinutes(1), account: "ACC-000002");

        Assert.Throws<ArgumentException>(() => Engine().Evaluate(current, [foreign]));
    }

    [Fact]
    public void Evaluate_CashDepositOf10000ToListedCountry_RaisesExactlyLargeCashAndHighRiskCountry()
    {
        var tx = Tx(10_000.00m, TransactionType.CashDeposit, TimeSpan.Zero, country: "KP");

        var alerts = Engine().Evaluate(tx, []);

        Assert.Equal(["large-cash", "high-risk-country"], alerts.Select(a => a.RuleId).ToList());
        Assert.All(alerts, a => Assert.Equal(tx.TransactionId, a.TransactionId));
    }

    [Fact]
    public void Evaluate_NothingSuspicious_RaisesNoAlerts()
    {
        Assert.Empty(Engine().Evaluate(Tx(100.00m, TransactionType.CardPayment, TimeSpan.Zero), []));
    }

    [Fact]
    public void Evaluate_WiderHistory_GivesTheSameAlertsAsTheWindowedHistory()
    {
        var current = Tx(9_000.00m, TransactionType.CashDeposit, TimeSpan.Zero);
        var inWindow = new List<Transaction>
        {
            Tx(9_000.00m, TransactionType.CashDeposit, TimeSpan.FromHours(3)),
            Tx(9_000.00m, TransactionType.CashDeposit, TimeSpan.FromHours(2)),
        };
        var outOfWindow = new List<Transaction>
        {
            Tx(9_000.00m, TransactionType.CashDeposit, TimeSpan.FromHours(30)),
            Tx(50_000.00m, TransactionType.CashDeposit, TimeSpan.FromHours(50), country: "KP"),
            Tx(100.00m, TransactionType.CardPayment, TimeSpan.FromMinutes(11)),
        };

        var narrow = Engine().Evaluate(current, inWindow);
        var wide = Engine().Evaluate(current, [.. outOfWindow, .. inWindow]);

        Assert.Equal(["structuring"], narrow.Select(a => a.RuleId).ToList());
        Assert.Equal(narrow.Select(a => a.RuleId), wide.Select(a => a.RuleId));
        Assert.Equal(narrow[0].RelatedTransactionIds, wide[0].RelatedTransactionIds);
    }

    [Fact]
    public void Replay_TwoAccountsSixTransactionsEachInTenMinutes_NoVelocityAlert()
    {
        var txs = new List<Transaction>();
        for (var i = 0; i < 6; i++)
        {
            txs.Add(Tx(100.00m, TransactionType.CardPayment, TimeSpan.FromMinutes(5 - i), account: "ACC-000001"));
            txs.Add(Tx(100.00m, TransactionType.CardPayment, TimeSpan.FromMinutes(5 - i), account: "ACC-000002"));
        }

        Assert.Empty(MonitorReplay.Run(Engine(), txs));
    }

    [Fact]
    public void Replay_InBandDepositsSplitAcrossAccounts_NoStructuringAlert()
    {
        var txs = new[]
        {
            Tx(9_000.00m, TransactionType.CashDeposit, TimeSpan.FromHours(3), account: "ACC-000001"),
            Tx(9_000.00m, TransactionType.CashDeposit, TimeSpan.FromHours(2), account: "ACC-000001"),
            Tx(9_000.00m, TransactionType.CashDeposit, TimeSpan.FromHours(1), account: "ACC-000002"),
        };

        Assert.Empty(MonitorReplay.Run(Engine(), txs));
    }

    [Fact]
    public void Replay_ThreeInBandDepositsOnOneAccount_FiresOnlyOnTheThird()
    {
        var txs = new[]
        {
            Tx(9_000.00m, TransactionType.CashDeposit, TimeSpan.FromHours(3)),
            Tx(9_000.00m, TransactionType.CashDeposit, TimeSpan.FromHours(2)),
            Tx(9_000.00m, TransactionType.CashDeposit, TimeSpan.FromHours(1)),
        };

        var raised = MonitorReplay.Run(Engine(), txs);

        var only = Assert.Single(raised);
        Assert.Equal("structuring", only.Alert.RuleId);
        Assert.Equal(txs[2].TransactionId, only.Transaction.TransactionId);
    }

    [Fact]
    public void Replay_TwelveTransactionsInTenMinutes_FiresOnTheEleventhAndTwelfth()
    {
        var txs = Enumerable.Range(0, 12)
            .Select(i => Tx(100.00m, TransactionType.CardPayment, TimeSpan.FromSeconds(60 - (i * 5))))
            .ToList();

        var raised = MonitorReplay.Run(Engine(), txs);

        Assert.Equal([txs[10].TransactionId, txs[11].TransactionId], raised.Select(r => r.Transaction.TransactionId).ToList());
        Assert.All(raised, r => Assert.Equal("velocity", r.Alert.RuleId));
    }
}
