using TxnWatch.Contracts;

namespace TxnWatch.Generator.Configuration;

/// <summary>Bound from the "Generator" configuration section; validated at startup.</summary>
internal sealed class GeneratorOptions
{
    public const string SectionName = "Generator";

    /// <summary>127.0.0.1, not "localhost": see BUILD_NOTES (Windows resolves localhost to ::1 first).</summary>
    public string BootstrapServers { get; set; } = "127.0.0.1:9092";

    public string Topic { get; set; } = Topics.Transactions;

    /// <summary>Target average rate, including injected scenario messages.</summary>
    public double MessagesPerSecond { get; set; } = 5;

    /// <summary>Size of the normal-traffic account pool (ACC-000001 ...).</summary>
    public int NumberOfAccounts { get; set; } = 2000;

    public string Currency { get; set; } = "CAD";

    /// <summary>ISO 3166-1 alpha-2 codes. No code default: the list lives in configuration.</summary>
    public IList<string> HighRiskCountries { get; } = new List<string>();

    /// <summary>
    /// Scenario name (see ScenarioNames) to the probability that a generated item is that scenario
    /// instead of one normal transaction. Missing names mean 0.
    /// </summary>
    public IDictionary<string, double> InjectionRates { get; } = new Dictionary<string, double>(StringComparer.Ordinal);

    /// <summary>Makes a run's amounts, timings and choices repeatable. Ids are always fresh.</summary>
    public int? RandomSeed { get; set; }

    /// <summary>How long shutdown waits for in-flight messages. Must stay under the host's shutdown timeout.</summary>
    public TimeSpan FlushTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan StatsInterval { get; set; } = TimeSpan.FromSeconds(10);
}
