using TxnWatch.Generator.Configuration;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Generator;

public class GeneratorOptionsValidatorTests
{
    private static readonly GeneratorOptionsValidator Validator = new();

    private static string[] FailuresFor(GeneratorOptions options)
    {
        var result = Validator.Validate(name: null, options);
        Assert.True(result.Failed, "expected validation to fail");
        return [.. result.Failures!];
    }

    private static void AssertFailsMentioning(GeneratorOptions options, string setting) =>
        Assert.Contains(FailuresFor(options), f => f.Contains(setting, StringComparison.Ordinal));

    [Fact]
    public void Validate_AppsettingsValues_Succeeds() =>
        Assert.True(Validator.Validate(name: null, Samples.ValidOptions()).Succeeded);

    [Fact]
    public void Validate_UnknownInjectionRateKey_FailsMentioningTheKey()
    {
        var o = Samples.ValidOptions();
        o.InjectionRates["large_cash"] = 0.001;

        AssertFailsMentioning(o, "large_cash");
    }

    [Fact]
    public void Validate_LowercaseCountry_FailsMentioningHighRiskCountries()
    {
        var o = Samples.ValidOptions();
        o.HighRiskCountries.Add("ir");

        AssertFailsMentioning(o, "HighRiskCountries");
    }

    [Fact]
    public void Validate_HomeCountryOnList_FailsMentioningHighRiskCountries()
    {
        var o = Samples.ValidOptions();
        o.HighRiskCountries.Add("CA");

        AssertFailsMentioning(o, "HighRiskCountries");
    }

    [Fact]
    public void Validate_EmptyHighRiskCountries_FailsMentioningHighRiskCountries()
    {
        var o = Samples.ValidOptions();
        o.HighRiskCountries.Clear();

        AssertFailsMentioning(o, "HighRiskCountries");
    }

    [Fact]
    public void Validate_TooFewAccountsForRate_FailsMentioningNumberOfAccounts()
    {
        var o = Samples.ValidOptions();
        o.NumberOfAccounts = 100;

        AssertFailsMentioning(o, "NumberOfAccounts");
    }

    [Fact]
    public void Validate_AccountsExactlyAtMinimumForRate_SucceedsAndOneFewerFails()
    {
        // 240 accounts per msg/s: 5 msg/s needs 1,200.
        var o = Samples.ValidOptions();
        o.MessagesPerSecond = 5;
        o.NumberOfAccounts = 1_200;
        Assert.True(Validator.Validate(name: null, o).Succeeded);

        o.NumberOfAccounts = 1_199;
        AssertFailsMentioning(o, "NumberOfAccounts");
    }

    [Fact]
    public void Validate_InjectionRatesSumAboveHalf_FailsMentioningInjectionRates()
    {
        var o = Samples.ValidOptions();
        foreach (var key in o.InjectionRates.Keys.ToList())
        {
            o.InjectionRates[key] = 0.1; // 8 x 0.1 = 0.8
        }

        AssertFailsMentioning(o, "InjectionRates");
    }

    [Fact]
    public void Validate_FlushTimeoutAtShutdownTimeout_FailsMentioningFlushTimeout()
    {
        var o = Samples.ValidOptions();
        o.FlushTimeout = TimeSpan.FromSeconds(30);

        AssertFailsMentioning(o, "FlushTimeout");
    }

    [Fact]
    public void Validate_FlushTimeoutJustUnderShutdownTimeout_Succeeds()
    {
        var o = Samples.ValidOptions();
        o.FlushTimeout = TimeSpan.FromSeconds(29);

        Assert.True(Validator.Validate(name: null, o).Succeeded);
    }

    [Fact]
    public void Validate_ZeroMessagesPerSecond_FailsMentioningMessagesPerSecond()
    {
        var o = Samples.ValidOptions();
        o.MessagesPerSecond = 0;

        AssertFailsMentioning(o, "MessagesPerSecond");
    }
}
