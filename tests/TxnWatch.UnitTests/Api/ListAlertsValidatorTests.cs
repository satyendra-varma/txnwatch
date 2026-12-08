using FluentValidation.Results;
using Microsoft.Extensions.Options;
using TxnWatch.Api.Alerts;

namespace TxnWatch.UnitTests.Api;

/// <summary>Every rule of the list query's validator, with the field it names, and the boundaries around each.</summary>
public class ListAlertsValidatorTests
{
    private static readonly DateTimeOffset T = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

    private static ListAlertsValidator ValidatorWithMax(int maxPageSize = 100) =>
        new(Options.Create(new AlertsOptions { MaxPageSize = maxPageSize }));

    private static ValidationResult Validate(
        AlertStatusFilter status = AlertStatusFilter.Open, string? rule = null, DateTimeOffset? from = null, DateTimeOffset? to = null,
        int page = 1, int pageSize = 25, int maxPageSize = 100) =>
        ValidatorWithMax(maxPageSize).Validate(new ListAlerts(status, rule, from, to, page, pageSize));

    [Fact]
    public void TheDefaultQuery_Passes() => Assert.True(Validate().IsValid);

    [Fact]
    public void AFullQuery_Passes() =>
        Assert.True(Validate(AlertStatusFilter.All, "R1-STRUCTURING", T, T.AddDays(1), page: 3, pageSize: 50).IsValid);

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(10_000, true)]
    [InlineData(10_001, false)]
    public void ThePage_IsBetween1And10000(int page, bool valid)
    {
        var result = Validate(page: page);

        Assert.Equal(valid, result.IsValid);
        if (!valid)
        {
            Assert.Equal("Page", Assert.Single(result.Errors).PropertyName);
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-5, false)]
    [InlineData(1, true)]
    [InlineData(100, true)]
    [InlineData(101, false)]
    [InlineData(1000, false)]
    public void ThePageSize_IsBetween1AndTheConfiguredMaximum(int pageSize, bool valid)
    {
        var result = Validate(pageSize: pageSize);

        Assert.Equal(valid, result.IsValid);
        if (!valid)
        {
            Assert.Equal("PageSize", Assert.Single(result.Errors).PropertyName);
        }
    }

    [Fact]
    public void TheMaximumPageSize_FollowsConfiguration()
    {
        Assert.True(Validate(pageSize: 50, maxPageSize: 50).IsValid);
        Assert.False(Validate(pageSize: 51, maxPageSize: 50).IsValid);
        Assert.True(Validate(pageSize: 500, maxPageSize: 500).IsValid);
    }

    [Fact]
    public void AStatusOutsideTheEnum_FailsOnStatus()
    {
        var result = Validate(status: (AlertStatusFilter)42);

        Assert.Equal("Status", Assert.Single(result.Errors).PropertyName);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("\t", false)]
    [InlineData("R", true)]
    public void ABlankRule_Fails_AnyOtherNonEmptyRulePasses(string rule, bool valid)
    {
        var result = Validate(rule: rule);

        Assert.Equal(valid, result.IsValid);
        if (!valid)
        {
            Assert.Equal("Rule", Assert.Single(result.Errors).PropertyName);
        }
    }

    [Fact]
    public void ANullRule_Passes() => Assert.True(Validate(rule: null).IsValid);

    [Theory]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public void TheRuleLength_IsAtMost64(int length, bool valid)
    {
        var result = Validate(rule: new string('R', length));

        Assert.Equal(valid, result.IsValid);
        if (!valid)
        {
            Assert.Equal("Rule", Assert.Single(result.Errors).PropertyName);
        }
    }

    [Fact]
    public void From_Alone_Passes() => Assert.True(Validate(from: T).IsValid);

    [Fact]
    public void To_Alone_Passes() => Assert.True(Validate(to: T).IsValid);

    [Fact]
    public void FromBeforeTo_Passes() => Assert.True(Validate(from: T, to: T.AddTicks(1)).IsValid);

    [Fact]
    public void FromEqualToTo_Fails_OnTo()
    {
        // from is inclusive and to exclusive: from == to selects nothing, so it is refused as a caller's mistake.
        var result = Validate(from: T, to: T);

        Assert.Equal("To", Assert.Single(result.Errors).PropertyName);
    }

    [Fact]
    public void FromAfterTo_Fails_OnTo()
    {
        var result = Validate(from: T.AddDays(1), to: T);

        Assert.Equal("To", Assert.Single(result.Errors).PropertyName);
    }

    [Fact]
    public void FromAndTo_AreComparedByInstant_NotByOffset()
    {
        // 11:00 at +01:00 is 10:00 UTC: the same instant as `T`.
        var sameInstant = new DateTimeOffset(2026, 12, 7, 11, 0, 0, TimeSpan.FromHours(1));

        Assert.False(Validate(from: T, to: sameInstant).IsValid);
    }

    [Fact]
    public void SeveralMistakes_AreAllReported()
    {
        var result = Validate(page: 0, pageSize: 0, rule: "", from: T, to: T);

        Assert.Equal(["Page", "PageSize", "Rule", "To"], result.Errors.Select(e => e.PropertyName).Order());
    }
}
