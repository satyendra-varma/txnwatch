using TxnWatch.Domain;
using TxnWatch.Domain.Rules;
using TxnWatch.Generator.Traffic;
using TxnWatch.UnitTests.Rules;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Generator;

public class BaselineTrafficTests
{
    private const int Count = 20_000;

    private static List<Transaction> Generate(int seed)
    {
        var clock = new TestClock(TestClock.Fixed.GetUtcNow());
        var baseline = new BaselineTraffic(new Random(seed), clock, numberOfAccounts: 1_200, "CAD", Samples.HighRisk);
        var list = new List<Transaction>(Count);
        for (var i = 0; i < Count; i++)
        {
            list.Add(baseline.Next());
            clock.Advance(TimeSpan.FromMilliseconds(200));
        }

        return list;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Next_FiveMessagesPerSecond_NeverFiresAnyRule(int seed)
    {
        var fired = MonitorReplay.Run(AmlRuleEngine.CreateDefault(Samples.HighRisk), Generate(seed));

        Assert.Empty(fired);
    }

    [Fact]
    public void Next_TwentyThousandTransactions_SatisfiesBaselineInvariants()
    {
        var txs = Generate(seed: 11);

        Assert.All(txs, t =>
        {
            Assert.StartsWith("ACC-", t.AccountId, StringComparison.Ordinal);
            Assert.DoesNotContain(t.CounterpartyCountry, Samples.HighRisk);
            if (t.IsCash)
            {
                Assert.True(t.Amount < 8_000.00m);
            }
        });
    }

    [Fact]
    public void Next_TwentyThousandTransactions_NoAccountExceedsFiveInAnyTenMinutes()
    {
        var txs = Generate(seed: 12);

        // Inclusive window: two transactions exactly 10 minutes apart count as the same window, so a sixth
        // transaction must come strictly more than 10 minutes after the first of the previous five.
        foreach (var account in txs.GroupBy(t => t.AccountId))
        {
            var times = account.Select(t => t.OccurredAt).Order().ToList();
            for (var i = 0; i + 5 < times.Count; i++)
            {
                Assert.True(times[i + 5] - times[i] > TimeSpan.FromMinutes(10), $"{account.Key} has 6 transactions inside one 10-minute window");
            }
        }
    }

    [Fact]
    public void Next_EveryAccountAtTheCap_ThrowsInsteadOfExceedingIt()
    {
        const int accounts = 1_000;
        var clock = new TestClock(TestClock.Fixed.GetUtcNow());
        var baseline = new BaselineTraffic(new Random(7), clock, accounts, "CAD", Samples.HighRisk);

        // 1,000 accounts x 5 = 5,000 slots, all taken at one instant. Random picks can't find the last few
        // free slots, so this also exercises the scan fallback.
        var txs = Enumerable.Range(0, accounts * 5).Select(_ => baseline.Next()).ToList();

        Assert.Equal(accounts, txs.Select(t => t.AccountId).Distinct().Count());
        Assert.All(txs.GroupBy(t => t.AccountId), g => Assert.Equal(5, g.Count()));
        Assert.Throws<InvalidOperationException>(() => baseline.Next());

        // Exactly 10 minutes later the earlier five still count; one tick later they don't.
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Throws<InvalidOperationException>(() => baseline.Next());

        clock.Advance(TimeSpan.FromTicks(1));
        Assert.StartsWith("ACC-", baseline.Next().AccountId, StringComparison.Ordinal);
    }
}
