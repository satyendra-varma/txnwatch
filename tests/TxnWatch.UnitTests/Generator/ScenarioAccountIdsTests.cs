using TxnWatch.Generator.Traffic;

namespace TxnWatch.UnitTests.Generator;

public class ScenarioAccountIdsTests
{
    [Fact]
    public void NewDemo_Always_StartsWithDemoPrefix() =>
        Assert.StartsWith("DEMO-", ScenarioAccountIds.NewDemo(), StringComparison.Ordinal);

    [Fact]
    public void NewInjected_Always_StartsWithInjPrefix() =>
        Assert.StartsWith("INJ-", ScenarioAccountIds.NewInjected(), StringComparison.Ordinal);

    [Fact]
    public void NewIds_Always_NeverLookLikeNormalAccounts()
    {
        for (var i = 0; i < 1_000; i++)
        {
            Assert.DoesNotContain("ACC-", ScenarioAccountIds.NewDemo(), StringComparison.Ordinal);
            Assert.DoesNotContain("ACC-", ScenarioAccountIds.NewInjected(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void NewInjected_TenThousandCalls_HasNoDuplicates()
    {
        var ids = Enumerable.Range(0, 10_000).Select(_ => ScenarioAccountIds.NewInjected()).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(10_000, ids.Count);
    }

    [Fact]
    public void NewDemo_TenThousandCalls_HasNoDuplicates()
    {
        var ids = Enumerable.Range(0, 10_000).Select(_ => ScenarioAccountIds.NewDemo()).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(10_000, ids.Count);
    }

    [Fact]
    public void Normal_FortyTwo_IsZeroPaddedToSixDigits() =>
        Assert.Equal("ACC-000042", ScenarioAccountIds.Normal(42));
}
