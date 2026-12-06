using System.Diagnostics.CodeAnalysis;
using TxnWatch.Contracts;

namespace TxnWatch.Generator.Traffic;

internal sealed record ScenarioDefinition(
    string Name,
    string Shape,
    string Expectation,
    Func<AmlScenarioBuilder, string, ScenarioBatch> Build)
{
    /// <summary>A trigger scenario raises its alert on its last transaction; a near miss raises none.</summary>
    public bool FiresAlert => !Name.EndsWith("-near-miss", StringComparison.Ordinal);
}

/// <summary>
/// The one list of scenarios: the demo command, the injection rates and the x-demo-scenario header
/// all use these names.
/// </summary>
internal static class ScenarioCatalog
{
    public static IReadOnlyList<ScenarioDefinition> All { get; } =
    [
        new(ScenarioNames.LargeCash,
            "1 cash deposit of exactly $10,000.00",
            "FIRES large cash (>= $10,000 is inclusive)",
            (b, a) => b.LargeCash(a)),
        new(ScenarioNames.LargeCashNearMiss,
            "1 cash deposit of $9,999.99",
            "must NOT fire large cash (one cent under)",
            (b, a) => b.LargeCashNearMiss(a)),
        new(ScenarioNames.Structuring,
            "3 cash deposits of $8,000-$9,999, sent now, occurredAt spread over the past ~20 hours",
            "FIRES structuring (3+ in-band deposits within 24h of event time)",
            (b, a) => b.Structuring(a)),
        new(ScenarioNames.StructuringNearMiss,
            "2 cash deposits of $8,000-$9,999, occurredAt spread over the past ~20 hours",
            "must NOT fire structuring (only 2 deposits)",
            (b, a) => b.StructuringNearMiss(a)),
        new(ScenarioNames.Velocity,
            "11 card payments, 30 seconds apart (5 minutes)",
            "FIRES velocity (more than 10 within 10 minutes)",
            (b, a) => b.Velocity(a)),
        new(ScenarioNames.VelocityNearMiss,
            "10 card payments, 30 seconds apart (4.5 minutes)",
            "must NOT fire velocity (exactly 10 is allowed)",
            (b, a) => b.VelocityNearMiss(a)),
        new(ScenarioNames.HighRiskCountry,
            "1 online wire to a country on the high-risk list",
            "FIRES high-risk country",
            (b, a) => b.HighRiskCountry(a)),
        new(ScenarioNames.HighRiskCountryNearMiss,
            "1 online wire to a foreign country NOT on the list",
            "must NOT fire high-risk country",
            (b, a) => b.HighRiskCountryNearMiss(a)),
    ];

    public static bool TryGet(string name, [NotNullWhen(true)] out ScenarioDefinition? scenario)
    {
        scenario = All.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));
        return scenario is not null;
    }
}
