using TxnWatch.Domain;
using TxnWatch.Generator.Configuration;

namespace TxnWatch.UnitTests.Support;

internal static class Samples
{
    public static readonly string[] HighRisk = ["KP", "IR", "MM"];

    public static Transaction Tx(
        decimal amount = 100.00m,
        TransactionType type = TransactionType.CardPayment,
        string country = "CA",
        string account = "ACC-000001",
        DateTimeOffset? at = null) =>
        new(Guid.CreateVersion7(), account, at ?? TestClock.Fixed.GetUtcNow(), amount, "CAD", type, Channel.Branch, country);

    /// <summary>Mirrors src/TxnWatch.Generator/appsettings.json.</summary>
    public static GeneratorOptions ValidOptions()
    {
        var o = new GeneratorOptions
        {
            BootstrapServers = "localhost:9092",
            Topic = "transactions",
            MessagesPerSecond = 5,
            NumberOfAccounts = 2000,
            Currency = "CAD",
            FlushTimeout = TimeSpan.FromSeconds(10),
            StatsInterval = TimeSpan.FromSeconds(10),
        };
        foreach (var c in HighRisk)
        {
            o.HighRiskCountries.Add(c);
        }

        o.InjectionRates["large-cash"] = 0.004;
        o.InjectionRates["large-cash-near-miss"] = 0.004;
        o.InjectionRates["structuring"] = 0.002;
        o.InjectionRates["structuring-near-miss"] = 0.002;
        o.InjectionRates["velocity"] = 0.001;
        o.InjectionRates["velocity-near-miss"] = 0.001;
        o.InjectionRates["high-risk-country"] = 0.004;
        o.InjectionRates["high-risk-country-near-miss"] = 0.004;
        return o;
    }
}
