using TxnWatch.Contracts;
using TxnWatch.Domain;
using TxnWatch.Generator.Traffic;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Scenarios;

public class ScenarioShapeTests
{
    private static readonly DateTimeOffset Now = TestClock.Fixed.GetUtcNow();

    private static ScenarioBatch Run(int seed, Func<AmlScenarioBuilder, string, ScenarioBatch> build) =>
        build(ScenarioTestData.NewBuilder(seed), "INJ-TEST000001");

    [Theory]
    [MemberData(nameof(ScenarioTestData.Seeds), MemberType = typeof(ScenarioTestData))]
    public void LargeCash_AnySeed_IsOneCashDepositOfExactlyTenThousand(int seed)
    {
        var tx = Assert.Single(Run(seed, (b, a) => b.LargeCash(a)).Transactions);

        Assert.Equal(10_000.00m, tx.Amount);
        Assert.Equal(TransactionType.CashDeposit, tx.Type);
        Assert.Equal(Now, tx.OccurredAt);
    }

    [Theory]
    [MemberData(nameof(ScenarioTestData.Seeds), MemberType = typeof(ScenarioTestData))]
    public void LargeCashNearMiss_AnySeed_IsOneCashDepositOfNineThousandNineNinetyNine(int seed)
    {
        var tx = Assert.Single(Run(seed, (b, a) => b.LargeCashNearMiss(a)).Transactions);

        Assert.Equal(9_999.99m, tx.Amount);
        Assert.Equal(TransactionType.CashDeposit, tx.Type);
    }

    [Theory]
    [MemberData(nameof(ScenarioTestData.Seeds), MemberType = typeof(ScenarioTestData))]
    public void Structuring_AnySeed_IsThreeInBandCashDepositsInTheLast24Hours(int seed) =>
        AssertStructuringShape(Run(seed, (b, a) => b.Structuring(a)).Transactions, expectedCount: 3);

    [Theory]
    [MemberData(nameof(ScenarioTestData.Seeds), MemberType = typeof(ScenarioTestData))]
    public void StructuringNearMiss_AnySeed_IsTwoInBandCashDepositsInTheLast24Hours(int seed) =>
        AssertStructuringShape(Run(seed, (b, a) => b.StructuringNearMiss(a)).Transactions, expectedCount: 2);

    private static void AssertStructuringShape(IReadOnlyList<Transaction> txs, int expectedCount)
    {
        Assert.Equal(expectedCount, txs.Count);
        Assert.All(txs, t =>
        {
            Assert.Equal(TransactionType.CashDeposit, t.Type);
            Assert.InRange(t.Amount, 8_000.00m, 9_999.99m);
            Assert.True(t.OccurredAt < Now, "occurredAt must be strictly in the past");
        });
        Assert.Equal(expectedCount, txs.Select(t => t.OccurredAt).Distinct().Count());
        Assert.Equal(txs.OrderBy(t => t.OccurredAt).Select(t => t.TransactionId), txs.Select(t => t.TransactionId));
        Assert.True(txs[^1].OccurredAt - txs[0].OccurredAt < TimeSpan.FromHours(24));
    }

    [Theory]
    [MemberData(nameof(ScenarioTestData.Seeds), MemberType = typeof(ScenarioTestData))]
    public void Velocity_AnySeed_IsElevenNonCashTransactionsWithinTenMinutes(int seed) =>
        AssertBurstShape(Run(seed, (b, a) => b.Velocity(a)).Transactions, expectedCount: 11);

    [Theory]
    [MemberData(nameof(ScenarioTestData.Seeds), MemberType = typeof(ScenarioTestData))]
    public void VelocityNearMiss_AnySeed_IsTenNonCashTransactionsWithinTenMinutes(int seed) =>
        AssertBurstShape(Run(seed, (b, a) => b.VelocityNearMiss(a)).Transactions, expectedCount: 10);

    private static void AssertBurstShape(IReadOnlyList<Transaction> txs, int expectedCount)
    {
        Assert.Equal(expectedCount, txs.Count);
        Assert.All(txs, t => Assert.False(t.IsCash));
        Assert.True(txs[^1].OccurredAt - txs[0].OccurredAt <= TimeSpan.FromMinutes(10));
    }

    [Theory]
    [MemberData(nameof(ScenarioTestData.Seeds), MemberType = typeof(ScenarioTestData))]
    public void HighRiskCountry_AnySeed_IsOneWireToAListedCountry(int seed)
    {
        var tx = Assert.Single(Run(seed, (b, a) => b.HighRiskCountry(a)).Transactions);

        Assert.Equal(TransactionType.Wire, tx.Type);
        Assert.Contains(tx.CounterpartyCountry, Samples.HighRisk);
    }

    [Theory]
    [MemberData(nameof(ScenarioTestData.Seeds), MemberType = typeof(ScenarioTestData))]
    public void HighRiskCountryNearMiss_AnySeed_IsOneWireToAForeignUnlistedCountry(int seed)
    {
        var tx = Assert.Single(Run(seed, (b, a) => b.HighRiskCountryNearMiss(a)).Transactions);

        Assert.Equal(TransactionType.Wire, tx.Type);
        Assert.DoesNotContain(tx.CounterpartyCountry, Samples.HighRisk);
        Assert.NotEqual("CA", tx.CounterpartyCountry);
    }

    [Theory]
    [MemberData(nameof(ScenarioTestData.ScenarioSeeds), MemberType = typeof(ScenarioTestData))]
    public void Build_AnyScenario_SatisfiesCommonInvariants(string scenario, int seed)
    {
        var batch = ScenarioTestData.Build(scenario, seed, "INJ-ABCDEF0123");

        Assert.Equal(scenario, batch.Scenario);
        Assert.Equal("INJ-ABCDEF0123", batch.AccountId);
        Assert.NotEmpty(batch.Transactions);
        Assert.All(batch.Transactions, t =>
        {
            Assert.Equal(batch.AccountId, t.AccountId);
            Assert.Equal(TimeSpan.Zero, t.OccurredAt.Offset);
            Assert.Equal(2, t.Amount.Scale);
            Assert.Equal(7, t.TransactionId.Version);
            Assert.Equal("CAD", t.Currency);
        });
        Assert.Equal(batch.Transactions.Count, batch.Transactions.Select(t => t.TransactionId).Distinct().Count());
        Assert.Equal(batch.Transactions.OrderBy(t => t.OccurredAt), batch.Transactions);
    }

    [Fact]
    public void Build_SameSeedAndClock_ProducesSameAmountsAndTimes()
    {
        var a = ScenarioTestData.Build(ScenarioNames.Structuring, seed: 7);
        var b = ScenarioTestData.Build(ScenarioNames.Structuring, seed: 7);

        Assert.Equal(a.Transactions.Select(t => (t.Amount, t.OccurredAt)), b.Transactions.Select(t => (t.Amount, t.OccurredAt)));
    }
}
