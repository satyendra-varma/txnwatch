using Microsoft.Extensions.Options;
using TxnWatch.Contracts;
using TxnWatch.Generator.Configuration;

namespace TxnWatch.Generator.Traffic;

/// <summary>Decides, item by item, whether to emit normal traffic or inject a scenario.</summary>
internal sealed class TrafficSource
{
    private readonly Random random;
    private readonly BaselineTraffic baseline;
    private readonly AmlScenarioBuilder scenarios;
    private readonly (ScenarioDefinition Scenario, double Rate)[] injections;

    public TrafficSource(IOptions<GeneratorOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        var o = options.Value;

        // Seeded: repeatable amounts, timings and choices. Unseeded: different every run.
        random = o.RandomSeed is { } seed ? new Random(seed) : new Random();
        baseline = new BaselineTraffic(random, time, o.NumberOfAccounts, o.Currency, o.HighRiskCountries);
        scenarios = new AmlScenarioBuilder(random, time, o.HighRiskCountries, o.Currency);

        // Catalog order, not dictionary order, so a seeded run picks the same scenarios every time.
        injections =
        [
            .. ScenarioCatalog.All
                .Select(s => (s, o.InjectionRates.TryGetValue(s.Name, out var rate) ? rate : 0))
                .Where(x => x.Item2 > 0),
        ];
    }

    public ScenarioBatch Next()
    {
        var roll = random.NextDouble();
        foreach (var (scenario, rate) in injections)
        {
            if (roll < rate)
            {
                return scenario.Build(scenarios, ScenarioAccountIds.NewInjected());
            }

            roll -= rate;
        }

        var tx = baseline.Next();
        return new ScenarioBatch(ScenarioNames.None, tx.AccountId, [tx]);
    }
}
