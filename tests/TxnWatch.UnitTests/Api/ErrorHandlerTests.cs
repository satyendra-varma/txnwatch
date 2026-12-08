using System.Text.Json;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Http;
using TxnWatch.Api.Errors;

namespace TxnWatch.UnitTests.Api;

/// <summary>
/// How a failure becomes the field a client sees in a 400's <c>errors</c>: from FluentValidation's property names, and from
/// the framework's binding failures. The integration tests then check the wire; these pin the mapping rules.
/// </summary>
public class ErrorHandlerTests
{
    [Theory]
    [InlineData("Reason", "reason")]
    [InlineData("PageSize", "pageSize")]
    [InlineData("reason", "reason")]
    [InlineData("A", "a")]
    [InlineData("Outcome.Value", "outcome.value")]
    [InlineData("Items[0].Name", "items[0].name")]
    [InlineData("By.Oid", "by.oid")]
    public void FieldName_IsCamelCase_PerSegment(string property, string expected) =>
        Assert.Equal(expected, ValidationExceptionHandler.FieldName(property));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void FieldName_OfARuleOnTheWholeMessage_IsBody(string? property) =>
        Assert.Equal("body", ValidationExceptionHandler.FieldName(property));

    [Fact]
    public void Errors_GroupByField_KeepEveryDistinctMessage()
    {
        var exception = new ValidationException(
        [
            new ValidationFailure("Reason", "A reason is required."),
            new ValidationFailure("Reason", "Too short."),
            new ValidationFailure("Reason", "Too short."),
            new ValidationFailure("Outcome", "An outcome is required."),
            new ValidationFailure("", "Whole message wrong."),
        ]);

        var errors = ValidationExceptionHandler.Errors(exception);

        Assert.Equal(["body", "outcome", "reason"], errors.Keys.Order());
        Assert.Equal(["A reason is required.", "Too short."], errors["reason"]);
        Assert.Equal(["An outcome is required."], errors["outcome"]);
        Assert.Equal(["Whole message wrong."], errors["body"]);
    }

    [Theory]
    [InlineData(null, "body")]
    [InlineData("", "body")]
    [InlineData("$", "body")]
    [InlineData("$.outcome", "outcome")]
    [InlineData("$.Outcome", "outcome")]
    [InlineData("$.closedBy", "closedBy")]
    [InlineData("$.a.b", "a.b")]
    [InlineData("outcome", "outcome")]
    public void FieldFromJsonPath_NamesTheMember(string? path, string expected) =>
        Assert.Equal(expected, BadRequestExceptionHandler.FieldFromJsonPath(path));

    [Fact]
    public void Describe_AnUnmappedMember_NamesItAndSaysWhoAndWhenComeFromElsewhere()
    {
        var json = new JsonException("The JSON property 'closedBy' could not be mapped to any .NET member contained in type 'X'.", "$.closedBy", 1, 2);

        var (field, message) = BadRequestExceptionHandler.Describe(new BadHttpRequestException("Failed to read parameter", StatusCodes.Status400BadRequest, json));

        Assert.Equal("closedBy", field);
        Assert.Contains("token", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_AValueThatDoesNotConvert_NamesTheField()
    {
        var json = new JsonException("The JSON value could not be converted to AlertOutcome.", "$.outcome", 1, 2);

        var (field, message) = BadRequestExceptionHandler.Describe(new BadHttpRequestException("Failed to read parameter", StatusCodes.Status400BadRequest, json));

        Assert.Equal("outcome", field);
        Assert.Equal("The value is not valid for this field.", message);
    }

    [Fact]
    public void Describe_MalformedJson_IsAboutTheBody()
    {
        var json = new JsonException("'}' is invalid after a property name.", "$", 1, 10);

        var (field, _) = BadRequestExceptionHandler.Describe(new BadHttpRequestException("Failed to read parameter", StatusCodes.Status400BadRequest, json));

        Assert.Equal("body", field);
    }

    [Fact]
    public void Describe_ABadQueryValue_NamesTheParameterInCamelCase()
    {
        var (field, message) = BadRequestExceptionHandler.Describe(
            new BadHttpRequestException("Failed to bind parameter \"int PageSize\" from \"abc\".", StatusCodes.Status400BadRequest));

        Assert.Equal("pageSize", field);
        Assert.Equal("The value is not valid for this field.", message);
    }

    [Fact]
    public void Describe_AMissingRequiredParameter_SaysAValueIsRequired()
    {
        var (field, message) = BadRequestExceptionHandler.Describe(
            new BadHttpRequestException("Required parameter \"CloseAlertRequest body\" was not provided from body.", StatusCodes.Status400BadRequest));

        Assert.Equal("body", field);
        Assert.Equal("A value is required.", message);
    }

    [Fact]
    public void Describe_AParameterWithoutAType_StillNamesIt()
    {
        var (field, _) = BadRequestExceptionHandler.Describe(
            new BadHttpRequestException("Failed to bind parameter \"status\" from \"Foo\".", StatusCodes.Status400BadRequest));

        Assert.Equal("status", field);
    }

    [Fact]
    public void Describe_AnythingElse_IsAboutTheBody_WithAGenericMessage()
    {
        var (field, message) = BadRequestExceptionHandler.Describe(new BadHttpRequestException("odd", StatusCodes.Status400BadRequest));

        Assert.Equal("body", field);
        Assert.Equal("The request could not be read.", message);
    }

    [Fact]
    public void Describe_OtherStatuses_KeepTheirOwnMessage()
    {
        var (field, message) = BadRequestExceptionHandler.Describe(new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge));

        Assert.Equal("body", field);
        Assert.Equal("Request body too large.", message);
    }
}
