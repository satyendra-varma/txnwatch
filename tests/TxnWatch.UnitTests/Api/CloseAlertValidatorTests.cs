using FluentValidation.Results;
using TxnWatch.Api.Alerts;
using TxnWatch.Api.Security;
using TxnWatch.Domain.Rules;

namespace TxnWatch.UnitTests.Api;

/// <summary>Every rule of the close command's validator, with the field it names, and the boundaries around each.</summary>
public class CloseAlertValidatorTests
{
    private static readonly CloseAlertValidator Validator = new();
    private static readonly Reviewer By = new(Guid.Parse("f0000000-0000-4000-8000-0000000000a1"), "Alice Fake");

    private static ValidationResult Validate(AlertOutcome? outcome, string? reason) =>
        Validator.Validate(new CloseAlert(Guid.NewGuid(), outcome, reason, By));

    [Fact]
    public void AValidCommand_Passes()
    {
        Assert.True(Validate(AlertOutcome.FalsePositive, "A reason of sufficient length.").IsValid);
        Assert.True(Validate(AlertOutcome.Escalated, "A reason of sufficient length.").IsValid);
    }

    [Fact]
    public void AMissingOutcome_FailsOnOutcome()
    {
        var result = Validate(null, "A reason of sufficient length.");

        var failure = Assert.Single(result.Errors);
        Assert.Equal("Outcome", failure.PropertyName);
    }

    [Fact]
    public void AnOutcomeOutsideTheEnum_FailsOnOutcome()
    {
        var result = Validate((AlertOutcome)99, "A reason of sufficient length.");

        Assert.Equal("Outcome", Assert.Single(result.Errors).PropertyName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n ")]
    public void ABlankReason_FailsOnReason_WithOneMessage(string? reason)
    {
        var result = Validate(AlertOutcome.FalsePositive, reason);

        var failure = Assert.Single(result.Errors);
        Assert.Equal("Reason", failure.PropertyName);
        Assert.Equal("A reason is required.", failure.ErrorMessage);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(9, false)]
    [InlineData(10, true)]
    [InlineData(11, true)]
    [InlineData(999, true)]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    [InlineData(5000, false)]
    public void TheReasonLength_IsBetween10And1000(int length, bool valid)
    {
        var result = Validate(AlertOutcome.Escalated, new string('x', length));

        Assert.Equal(valid, result.IsValid);
        if (!valid)
        {
            Assert.Equal("Reason", Assert.Single(result.Errors).PropertyName);
        }
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public void TheReasonLength_CountsTrimmedCharacters(int trimmedLength, bool valid)
    {
        // Ten spaces either side: they don't count, and the stored reason is the trimmed one.
        var padded = new string(' ', 10) + new string('x', trimmedLength) + new string('\t', 10);

        Assert.Equal(valid, Validate(AlertOutcome.FalsePositive, padded).IsValid);
    }

    [Fact]
    public void AReasonOfTenSpacesAndAWord_IsTooShort()
    {
        Assert.False(Validate(AlertOutcome.FalsePositive, "          ok          ").IsValid);
    }

    [Fact]
    public void AMissingOutcomeAndReason_ReportBothFields()
    {
        var result = Validate(null, null);

        Assert.Equal(["Outcome", "Reason"], result.Errors.Select(e => e.PropertyName).Order());
    }
}
