using TxnWatch.Domain;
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
        var fired = ReferenceAmlRules.Evaluate(Generate(seed), Samples.HighRisk);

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

        // Half-open window: two transactions exactly 10 minutes apart are not in the same window.
        foreach (var account in txs.GroupBy(t => t.AccountId))
        {
            var times = account.Select(t => t.OccurredAt).Order().ToList();
            for (var i = 0; i + 5 < times.Count; i++)
            {
                Assert.True(times[i + 5] - times[i] >= TimeSpan.FromMinutes(10), $"{account.Key} has 6 transactions inside one 10-minute window");
            }
        }
    }
}
