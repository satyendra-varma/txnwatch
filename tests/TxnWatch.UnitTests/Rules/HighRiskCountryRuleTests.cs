using TxnWatch.Domain;
using TxnWatch.Domain.Rules;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Rules;

public class HighRiskCountryRuleTests
{
    private readonly HighRiskCountryRule rule = new(Samples.HighRisk);

    [Theory]
    [InlineData("KP")]
    [InlineData("IR")]
    [InlineData("MM")]
    public void Evaluate_CounterpartyOnTheList_Fires(string country)
    {
        var tx = Samples.Tx(50.00m, country: country, account: "ACC-000007");

        var alert = rule.Evaluate(tx, []);

        Assert.NotNull(alert);
        Assert.Equal(tx.TransactionId, alert.TransactionId);
        Assert.Equal("ACC-000007", alert.AccountId);
        Assert.Equal("high-risk-country", alert.RuleId);
        Assert.Contains(country, alert.Reason, StringComparison.Ordinal);
        Assert.Empty(alert.RelatedTransactionIds);
    }

    [Theory]
    [InlineData("CA")]
    [InlineData("US")]
    [InlineData("KR")]
    public void Evaluate_CounterpartyNotOnTheList_DoesNotFire(string country)
    {
        Assert.Null(rule.Evaluate(Samples.Tx(50.00m, country: country), []));
    }

    [Fact]
    public void Evaluate_ListIsConfiguration_AnotherListFiresOnOtherCountries()
    {
        var other = new HighRiskCountryRule(["SY"]);

        Assert.NotNull(other.Evaluate(Samples.Tx(country: "SY"), []));
        Assert.Null(other.Evaluate(Samples.Tx(country: "KP"), []));
    }

    [Fact]
    public void Constructor_EmptyList_Throws()
    {
        Assert.Throws<ArgumentException>(() => new HighRiskCountryRule([]));
    }

    [Theory]
    [InlineData("kp")]
    [InlineData("Kp")]
    [InlineData("PRK")]
    [InlineData("K")]
    [InlineData("")]
    [InlineData("K1")]
    public void Constructor_InvalidCode_Throws(string code)
    {
        Assert.Throws<ArgumentException>(() => new HighRiskCountryRule(["IR", code]));
    }

    [Fact]
    public void RuleIdAndLookBack_AreStable()
    {
        Assert.Equal("high-risk-country", rule.RuleId);
        Assert.Equal(RuleIds.HighRiskCountry, rule.RuleId);
        Assert.Equal(TimeSpan.Zero, rule.LookBack);
    }
}
