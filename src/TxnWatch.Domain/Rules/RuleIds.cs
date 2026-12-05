namespace TxnWatch.Domain.Rules;

/// <summary>The rule ids stored with alerts. Changing one is a data migration, not a rename.</summary>
public static class RuleIds
{
    public const string LargeCash = "large-cash";
    public const string Structuring = "structuring";
    public const string Velocity = "velocity";
    public const string HighRiskCountry = "high-risk-country";

    public static IReadOnlyList<string> All { get; } = [LargeCash, Structuring, Velocity, HighRiskCountry];
}
