using TxnWatch.Domain.Rules;
using TxnWatch.UnitTests.Rules;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Scenarios;

public class ScenarioRuleTests
{
    [Theory]
    [MemberData(nameof(ScenarioTestData.ScenarioSeeds), MemberType = typeof(ScenarioTestData))]
    public void Build_AnyScenario_FiresExactlyItsOwnRuleOnTheLastTransactionOrNothing(string scenario, int seed)
    {
        var batch = ScenarioTestData.Build(scenario, seed);

        var raised = MonitorReplay.Run(AmlRuleEngine.CreateDefault(Samples.HighRisk), batch.Transactions);

        var expected = ScenarioTestData.ExpectedRule(scenario);
        if (expected is null)
        {
            Assert.Empty(raised);
            return;
        }

        var only = Assert.Single(raised);
        Assert.Equal(expected, only.Alert.RuleId);
        Assert.Equal(batch.Transactions[^1].TransactionId, only.Alert.TransactionId);
        Assert.Equal(batch.Transactions[^1].TransactionId, only.Transaction.TransactionId);
    }
}
