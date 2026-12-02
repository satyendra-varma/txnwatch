using System.Globalization;
using Microsoft.Extensions.Options;
using TxnWatch.Generator.Traffic;

namespace TxnWatch.Generator.Configuration;

/// <summary>
/// Fails startup on configuration that is wrong (typos, impossible values) or that would make normal
/// traffic trip an AML rule by accident.
/// </summary>
internal sealed class GeneratorOptionsValidator : IValidateOptions<GeneratorOptions>
{
    /// <summary>Host shutdown timeout; flushing has to finish inside it.</summary>
    public static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(30);

    public ValidateOptionsResult Validate(string? name, GeneratorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.BootstrapServers))
        {
            failures.Add("BootstrapServers is required.");
        }

        if (string.IsNullOrWhiteSpace(options.Topic))
        {
            failures.Add("Topic is required.");
        }

        if (options.MessagesPerSecond is <= 0 or > 1_000)
        {
            failures.Add("MessagesPerSecond must be greater than 0 and at most 1000.");
        }

        if (options.NumberOfAccounts is < 10 or > 1_000_000)
        {
            failures.Add("NumberOfAccounts must be between 10 and 1,000,000.");
        }
        else
        {
            var minimum = (int)Math.Ceiling(options.MessagesPerSecond * BaselineTraffic.MinimumAccountsPerMessagePerSecond);
            if (options.NumberOfAccounts < minimum)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture,
                    $"NumberOfAccounts must be at least {minimum} at {options.MessagesPerSecond} msg/s, so normal traffic stays " +
                    $"far below the velocity rule (at most {BaselineTraffic.MaxPerAccountPerVelocityWindow} per account per 10 minutes)."));
            }
        }

        if (!IsUpperAscii(options.Currency, 3))
        {
            failures.Add("Currency must be a 3-letter uppercase ISO 4217 code, e.g. CAD.");
        }

        ValidateCountries(options, failures);
        ValidateInjectionRates(options, failures);

        if (options.FlushTimeout <= TimeSpan.Zero || options.FlushTimeout >= ShutdownTimeout)
        {
            failures.Add($"FlushTimeout must be greater than zero and less than the host shutdown timeout ({ShutdownTimeout.TotalSeconds:0}s).");
        }

        if (options.StatsInterval < TimeSpan.FromSeconds(1))
        {
            failures.Add("StatsInterval must be at least one second.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void ValidateCountries(GeneratorOptions options, List<string> failures)
    {
        if (options.HighRiskCountries.Count == 0)
        {
            failures.Add("HighRiskCountries must list at least one ISO 3166-1 alpha-2 code.");
            return;
        }

        foreach (var code in options.HighRiskCountries.Where(c => !IsUpperAscii(c, 2)))
        {
            failures.Add($"HighRiskCountries entry '{code}' is not a 2-letter uppercase ISO 3166-1 alpha-2 code.");
        }

        if (options.HighRiskCountries.Contains(CountryPool.Home, StringComparer.Ordinal))
        {
            failures.Add($"HighRiskCountries must not contain the home country {CountryPool.Home}: every domestic transaction would fire the rule.");
        }

        if (!CountryPool.Foreign.Except(options.HighRiskCountries, StringComparer.Ordinal).Any())
        {
            failures.Add("HighRiskCountries covers every foreign country in the pool; the near-miss scenario needs one that isn't listed.");
        }
    }

    private static void ValidateInjectionRates(GeneratorOptions options, List<string> failures)
    {
        foreach (var (scenario, rate) in options.InjectionRates)
        {
            if (!ScenarioCatalog.TryGet(scenario, out _))
            {
                failures.Add($"InjectionRates has unknown scenario '{scenario}'. Known: {string.Join(", ", ScenarioCatalog.All.Select(s => s.Name))}.");
            }

            if (double.IsNaN(rate) || rate < 0 || rate > 0.1)
            {
                failures.Add($"InjectionRates['{scenario}'] must be between 0 and 0.1.");
            }
        }

        if (options.InjectionRates.Values.Sum() > 0.5)
        {
            failures.Add("InjectionRates must add up to at most 0.5: most traffic should be normal.");
        }
    }

    private static bool IsUpperAscii(string? value, int length) =>
        value is not null && value.Length == length && value.All(char.IsAsciiLetterUpper);
}
