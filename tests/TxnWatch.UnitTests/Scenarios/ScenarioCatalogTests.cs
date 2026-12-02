using TxnWatch.Contracts;
using TxnWatch.Generator.Traffic;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Scenarios;

public class ScenarioCatalogTests
{
    [Fact]
    public void All_Always_HasEightEntries() =>
        Assert.Equal(8, ScenarioCatalog.All.Count);

    [Fact]
    public void All_Always_HasUniqueNamesMatchingScenarioNamesExceptNone()
    {
        var names = ScenarioCatalog.All.Select(s => s.Name).ToList();

        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(ScenarioNames.None, names);
        Assert.Equal(ScenarioTestData.AllScenarios.Order(StringComparer.Ordinal), names.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AllScenarioNameConstants_Reflection_AreAllInCatalogOrNone()
    {
        var constants = typeof(ScenarioNames).GetFields()
            .Where(f => f.IsLiteral)
            .Select(f => (string)f.GetRawConstantValue()!)
            .Where(v => v != ScenarioNames.None);

        Assert.Equal(constants.Order(StringComparer.Ordinal), ScenarioCatalog.All.Select(s => s.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Build_EveryEntry_ProducesBatchNamedAfterTheEntry()
    {
        var builder = ScenarioTestData.NewBuilder(seed: 1);

        foreach (var entry in ScenarioCatalog.All)
        {
            var batch = entry.Build(builder, "INJ-X");
            Assert.Equal(entry.Name, batch.Scenario);
        }
    }

    [Fact]
    public void TryGet_UnknownName_ReturnsFalse() =>
        Assert.False(ScenarioCatalog.TryGet("large_cash", out _));

    [Fact]
    public void TryGet_KnownName_ReturnsEntry()
    {
        Assert.True(ScenarioCatalog.TryGet(ScenarioNames.Velocity, out var entry));
        Assert.Equal(ScenarioNames.Velocity, entry.Name);
    }
}
