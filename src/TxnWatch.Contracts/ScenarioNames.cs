namespace TxnWatch.Contracts;

/// <summary>Values of the <see cref="MessageHeaders.DemoScenario"/> header. Also the demo command's names.</summary>
public static class ScenarioNames
{
    public const string None = "none";

    public const string LargeCash = "large-cash";
    public const string LargeCashNearMiss = "large-cash-near-miss";

    public const string Structuring = "structuring";
    public const string StructuringNearMiss = "structuring-near-miss";

    public const string Velocity = "velocity";
    public const string VelocityNearMiss = "velocity-near-miss";

    public const string HighRiskCountry = "high-risk-country";
    public const string HighRiskCountryNearMiss = "high-risk-country-near-miss";
}
