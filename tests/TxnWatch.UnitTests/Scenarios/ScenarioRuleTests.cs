using TxnWatch.UnitTests.Rules;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Scenarios;

public class ScenarioRuleTests
{
    [Theory]
    [MemberData(nameof(ScenarioTestData.ScenarioSeeds), MemberType = typeof(ScenarioTestData))]
    public void Build_AnyScenario_FiresExactlyItsOwnRuleOrNothing(string scenario, int seed)
    {
        var batch = ScenarioTestData.Build(scenario, seed);

        var fired = ReferenceAmlRules.Evaluate(batch.Transactions, Samples.HighRisk);

        var expected = ScenarioTestData.ExpectedRule(scenario);
        if (expected is { } rule)
        {
            Assert.Equal([rule], fired);
        }
        else
        {
            Assert.Empty(fired);
        }
    }
}
