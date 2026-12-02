namespace TxnWatch.Generator.Traffic;

/// <summary>Countries the generator draws from. High-risk countries come from configuration.</summary>
internal static class CountryPool
{
    public const string Home = "CA";

    /// <summary>Foreign counterparties for normal traffic and for the high-risk near-miss.</summary>
    public static IReadOnlyList<string> Foreign { get; } =
        ["US", "GB", "FR", "DE", "NL", "CH", "JP", "SG", "AU", "MX", "BR", "IN"];
}
