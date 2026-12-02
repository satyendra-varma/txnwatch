using Microsoft.Extensions.Options;
using TxnWatch.Contracts;
using TxnWatch.Generator.Configuration;
using TxnWatch.Generator.Traffic;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Generator;

public class TrafficSourceTests
{
    private static TrafficSource Create(int? seed, double rate = 0.05)
    {
        var o = Samples.ValidOptions();
        o.RandomSeed = seed;
        foreach (var key in o.InjectionRates.Keys.ToList())
        {
            o.InjectionRates[key] = rate;
        }

        return new TrafficSource(Options.Create(o), new TestClock(TestClock.Fixed.GetUtcNow()));
    }

    [Fact]
    public void Next_HighInjectionRates_InjectedBatchesUseInjAccountsAndNamedScenarios()
    {
        var source = Create(seed: 5);
        var batches = Enumerable.Range(0, 2_000).Select(_ => source.Next()).ToList();

        var injected = batches.Where(b => b.Scenario != ScenarioNames.None).ToList();
        var normal = batches.Where(b => b.Scenario == ScenarioNames.None).ToList();

        Assert.NotEmpty(injected);
        Assert.NotEmpty(normal);
        Assert.All(injected, b =>
        {
            Assert.StartsWith("INJ-", b.AccountId, StringComparison.Ordinal);
            Assert.True(ScenarioCatalog.TryGet(b.Scenario, out _));
        });
        Assert.All(normal, b =>
        {
            Assert.StartsWith("ACC-", b.AccountId, StringComparison.Ordinal);
            Assert.Single(b.Transactions);
        });
        Assert.Equal(8, injected.Select(b => b.Scenario).Distinct().Count());
    }

    [Fact]
    public void Next_ZeroInjectionRates_ProducesOnlyNormalTraffic()
    {
        var source = Create(seed: 5, rate: 0);

        Assert.All(Enumerable.Range(0, 500).Select(_ => source.Next()), b => Assert.Equal(ScenarioNames.None, b.Scenario));
    }

    [Fact]
    public void Next_SameSeed_ProducesSameScenarioAndAmountSequence()
    {
        var a = Create(seed: 99);
        var b = Create(seed: 99);

        var first = Enumerable.Range(0, 500).Select(_ => Summarise(a.Next())).ToList();
        var second = Enumerable.Range(0, 500).Select(_ => Summarise(b.Next())).ToList();

        Assert.Equal(first, second);
    }

    [Fact]
    public void Next_DifferentSeeds_ProduceDifferentSequences()
    {
        var a = Create(seed: 1);
        var b = Create(seed: 2);

        Assert.NotEqual(
            Enumerable.Range(0, 200).Select(_ => Summarise(a.Next())),
            Enumerable.Range(0, 200).Select(_ => Summarise(b.Next())));
    }

    private static string Summarise(ScenarioBatch batch) =>
        batch.Scenario + ":" + string.Join(',', batch.Transactions.Select(t => t.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture)));
}
