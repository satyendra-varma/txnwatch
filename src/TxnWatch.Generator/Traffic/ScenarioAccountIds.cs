namespace TxnWatch.Generator.Traffic;

/// <summary>
/// Account id spaces that never overlap. Normal traffic uses ACC-; scenarios always get a brand-new
/// account, so stream traffic can't add a transaction to a near-miss (10 + 1 = 11 would fire velocity)
/// and running the same demo twice can't add up (2 + 2 structuring deposits = 4 would fire).
/// Scenario ids are never seeded: a seed repeats the shape of a run, not its identities.
/// </summary>
internal static class ScenarioAccountIds
{
    public const string NormalPrefix = "ACC-";
    public const string DemoPrefix = "DEMO-";
    public const string InjectedPrefix = "INJ-";

    public static string Normal(int number) => $"{NormalPrefix}{number:D6}";

    public static string NewDemo() => DemoPrefix + RandomSuffix();

    public static string NewInjected() => InjectedPrefix + RandomSuffix();

    // 10 hex chars of a v4 GUID = 40 random bits.
    private static string RandomSuffix() => Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
}
