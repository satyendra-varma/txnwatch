using TxnWatch.Contracts;
using TxnWatch.Generator.Traffic;
using TxnWatch.UnitTests.Rules;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Scenarios;

internal static class ScenarioTestData
{
    public const int SeedCount = 25;

    public static readonly string[] AllScenarios =
    [
        ScenarioNames.LargeCash, ScenarioNames.LargeCashNearMiss,
        ScenarioNames.Structuring, ScenarioNames.StructuringNearMiss,
        ScenarioNames.Velocity, ScenarioNames.VelocityNearMiss,
        ScenarioNames.HighRiskCountry, ScenarioNames.HighRiskCountryNearMiss,
    ];

    /// <summary>The rule each scenario must fire; null means the near-miss must fire nothing.</summary>
    public static AmlRule? ExpectedRule(string scenario) => scenario switch
    {
        ScenarioNames.LargeCash => AmlRule.LargeCash,
        ScenarioNames.Structuring => AmlRule.Structuring,
        ScenarioNames.Velocity => AmlRule.Velocity,
        ScenarioNames.HighRiskCountry => AmlRule.HighRiskCountry,
        _ => null,
    };

    public static TheoryData<int> Seeds()
    {
        var data = new TheoryData<int>();
        for (var seed = 1; seed <= SeedCount; seed++)
        {
            data.Add(seed);
        }

        return data;
    }

    public static TheoryData<string, int> ScenarioSeeds()
    {
        var data = new TheoryData<string, int>();
        foreach (var scenario in AllScenarios)
        {
            for (var seed = 1; seed <= SeedCount; seed++)
            {
                data.Add(scenario, seed);
            }
        }

        return data;
    }

    public static AmlScenarioBuilder NewBuilder(int seed, TestClock? clock = null) =>
        new(new Random(seed), clock ?? TestClock.Fixed, Samples.HighRisk, "CAD");

    public static ScenarioBatch Build(string scenario, int seed, string accountId = "INJ-TEST000001")
    {
        Assert.True(ScenarioCatalog.TryGet(scenario, out var definition));
        return definition.Build(NewBuilder(seed), accountId);
    }
}
