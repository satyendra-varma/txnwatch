using System.Net;
using Serilog.Events;
using SerilogEvent = Serilog.Events.LogEvent;
using Xunit;

namespace TxnWatch.IntegrationTests.Api;

/// <summary>
/// What the API writes to its logs (and so, in Development, to Splunk). A capturing sink in DI receives every event after the
/// masking enricher. Allowed: the user's oid, the alert's trace id, the length of a reason. Never: a token, a person's name,
/// an email, the text of a close reason.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ApiLoggingTests(ApiFixture fixture) : ApiTestBase(fixture), IClassFixture<ApiFixture>
{
    private const string SecretReason = "Customer 4471 explained the cash: sold a car, see invoice zzq-secret-77.";
    private const string AlertTrace = "fedcba9876543210fedcba9876543210";

    [Fact]
    public async Task AfterAReviewerClosesAnAlert_AndATokenIsRejected_NothingSecretIsInAnyLogEvent()
    {
        var id = await Db.SeedAlertAsync(traceId: AlertTrace);
        using var client = Factory.CreateClient();
        var reviewer = FakeToken.Reviewer(name: FakeToken.DistinctiveName);
        var reviewerJwt = reviewer.Build();
        var rejected = FakeToken.Reviewer();
        rejected.Audience = "f0000000-0000-4000-8000-0000000000ff";
        var rejectedJwt = rejected.Build();

        var closed = await CloseAsync(client, id, reviewerJwt, $$"""{"outcome":"Escalated","reason":"  {{SecretReason}}  "}""");
        var refused = await GetAsync(client, "/alerts", rejectedJwt);
        var conflict = await CloseAsync(client, id, reviewerJwt, $$"""{"outcome":"FalsePositive","reason":"{{SecretReason}}"}""");
        var forbidden = await CloseAsync(client, id, FakeToken.Reader().Build(), $$"""{"outcome":"FalsePositive","reason":"{{SecretReason}}"}""");

        Assert.Equal(HttpStatusCode.OK, closed.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        // The request lines are written just after the response is: wait until all four are in.
        foreach (var status in new[] { 200, 401, 409, 403 })
        {
            await HealthTests.WaitForEventAsync(Factory.Logs, e => IsRequestLine(e) && StatusOf(e) == status);
        }

        var forbiddenTexts = new Dictionary<string, string>
        {
            ["the reviewer's token"] = reviewerJwt,
            ["the rejected token"] = rejectedJwt,
            ["a token's payload"] = reviewerJwt.Split('.')[1],
            ["the user's name"] = FakeToken.DistinctiveName,
            ["the user's name (part)"] = "Quuxbert",
            ["the preferred_username"] = FakeToken.DistinctiveUsername,
            ["the email's local part"] = "zephyrine.quuxbert",
            ["the close reason"] = SecretReason,
            ["the close reason (part)"] = "zzq-secret-77",
            ["the customer in the reason"] = "4471",
            [JwtRedactionMarker] = JwtRedactionMarker,
        };

        var events = Factory.Logs.Events;
        Assert.NotEmpty(events);
        foreach (var logEvent in events)
        {
            var text = CapturingSink.Everything(logEvent);
            foreach (var (what, secret) in forbiddenTexts)
            {
                Assert.False(
                    text.Contains(secret, StringComparison.OrdinalIgnoreCase),
                    $"{what} appears in a log event (EventId {CapturingSink.EventId(logEvent)}, {logEvent.Level}): {Describe(logEvent)}");
            }
        }
    }

    [Fact]
    public async Task TheRequestLine_CarriesTheCallersOid_NotTheirNameOrEmail()
    {
        var id = await Db.SeedAlertAsync();
        var oid = Guid.NewGuid();
        using var client = Factory.CreateClient();

        await CloseAsync(client, id, FakeToken.Reviewer(oid.ToString()).Build());

        var line = await HealthTests.WaitForEventAsync(Factory.Logs, e => IsRequestLine(e) && StatusOf(e) == 200);
        Assert.Equal(oid, Assert.IsType<ScalarValue>(line.Properties["UserOid"]).Value);
        Assert.Equal(LogEventLevel.Information, line.Level);
        Assert.Contains($"/alerts/{id}/close", CapturingSink.Everything(line), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRequestLine_OfAnAnonymousRequest_HasNoUserOid()
    {
        using var client = Factory.CreateClient();

        await GetAsync(client, "/alerts");

        var line = await HealthTests.WaitForEventAsync(Factory.Logs, e => IsRequestLine(e) && StatusOf(e) == 401);
        Assert.False(line.Properties.ContainsKey("UserOid"));
    }

    [Fact]
    public async Task TheRequestLine_HasNoQueryString_AndNoHeaders()
    {
        using var client = Factory.CreateClient();
        var token = FakeToken.Reader().Build();

        await GetAsync(client, "/alerts?rule=SECRET-RULE-QUERY&pageSize=3", token);

        var line = await HealthTests.WaitForEventAsync(Factory.Logs, e => IsRequestLine(e) && StatusOf(e) == 200);
        var text = CapturingSink.Everything(line);
        Assert.DoesNotContain("SECRET-RULE-QUERY", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Authorization", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Bearer", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRequestLine_CarriesTheTraceId()
    {
        using var client = Factory.CreateClient();

        await GetAsync(client, "/alerts", FakeToken.Reader().Build());

        // ASP.NET Core's request Activity: Serilog.Extensions.Logging adds its TraceId to every event written inside it.
        var line = await HealthTests.WaitForEventAsync(Factory.Logs, e => IsRequestLine(e) && StatusOf(e) == 200);
        Assert.Matches("^[0-9a-f]{32}$", line.TraceId?.ToHexString() ?? string.Empty);
    }

    [Fact]
    public async Task AlertClosed_CarriesTheAlertsTraceId_AndTheReasonsLength_NotItsText()
    {
        var id = await Db.SeedAlertAsync(traceId: AlertTrace);
        var oid = Guid.NewGuid();
        using var client = Factory.CreateClient();

        await CloseAsync(client, id, FakeToken.Reviewer(oid.ToString()).Build(), $$"""{"outcome":"Escalated","reason":"  {{SecretReason}}  "}""");

        var closed = await HealthTests.WaitForEventAsync(Factory.Logs, e => CapturingSink.EventId(e) == 4001);
        Assert.Equal(LogEventLevel.Information, closed.Level);
        Assert.Equal(AlertTrace, Scalar(closed, "AlertTraceId"));
        Assert.Equal(SecretReason.Length, Scalar(closed, "ReasonLength"));
        Assert.Equal(id, Scalar(closed, "AlertId"));
        Assert.Equal(oid, Scalar(closed, "ReviewerOid"));
        Assert.Equal("Escalated", Scalar(closed, "Outcome")?.ToString());
        Assert.False(closed.Properties.ContainsKey("Reason"));
        Assert.False(closed.Properties.ContainsKey("ReviewerName"));
    }

    [Fact]
    public async Task ARejectedToken_IsLoggedAsTheFailureTypeOnly()
    {
        using var client = Factory.CreateClient();
        var token = FakeToken.Reviewer();
        token.Audience = "f0000000-0000-4000-8000-0000000000ff";

        await GetAsync(client, "/alerts", token.Build());

        var rejected = await HealthTests.WaitForEventAsync(Factory.Logs, e => CapturingSink.EventId(e) == 4003);
        Assert.Equal("SecurityTokenInvalidAudienceException", Scalar(rejected, "FailureType"));
        Assert.Null(rejected.Exception);
    }

    [Fact]
    public async Task ALateAlreadyClosedClose_IsLoggedWithBothOids_AndNoNames()
    {
        var id = await Db.SeedAlertAsync();
        var firstOid = Guid.NewGuid();
        var secondOid = Guid.NewGuid();
        using var client = Factory.CreateClient();
        await CloseAsync(client, id, FakeToken.Reviewer(firstOid.ToString(), "Alice Fake").Build());

        await CloseAsync(client, id, FakeToken.Reviewer(secondOid.ToString(), "Bob Fake").Build());

        var late = await HealthTests.WaitForEventAsync(Factory.Logs, e => CapturingSink.EventId(e) == 4002);
        Assert.Equal(secondOid, Scalar(late, "ReviewerOid"));
        Assert.Equal(firstOid, Scalar(late, "ClosedByOid"));
        Assert.DoesNotContain("Alice", CapturingSink.Everything(late), StringComparison.Ordinal);
        Assert.DoesNotContain("Bob", CapturingSink.Everything(late), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AReviewerTokenWithoutAnOid_IsLoggedAsAWarning_WithTheAlertId()
    {
        var id = await Db.SeedAlertAsync();
        using var client = Factory.CreateClient();
        var token = FakeToken.Reviewer();
        token.Oid = null;

        await CloseAsync(client, id, token.Build());

        var warning = await HealthTests.WaitForEventAsync(Factory.Logs, e => CapturingSink.EventId(e) == 4004);
        Assert.Equal(LogEventLevel.Warning, warning.Level);
        Assert.Equal(id, Scalar(warning, "AlertId"));
    }

    [Fact]
    public async Task AClientMistake_IsLoggedAsThe400ItWas_AtInformation_WithoutTheException_OrTheInput()
    {
        // A regression test for sub-agent B's finding: with request logging inside the exception handler, the request
        // logger saw the exception pass through and logged every 400 as "responded 500" at Error, with the exception's
        // text, which quotes the bad value ("Failed to bind parameter ... from \"<value>\"").
        var id = await Db.SeedAlertAsync();
        using var client = Factory.CreateClient();
        const string BadStatus = "zzqboguspending";
        const string ShortReason = "zzq-short";

        var bindingFailure = await GetAsync(client, $"/alerts?status={BadStatus}", FakeToken.Reader().Build());
        var validationFailure = await CloseAsync(client, id, FakeToken.Reviewer().Build(), $$"""{"outcome":"Escalated","reason":"{{ShortReason}}"}""");

        Assert.Equal(HttpStatusCode.BadRequest, bindingFailure.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, validationFailure.StatusCode);
        var lines = new[]
        {
            // Either status, so that the old order fails on the assertions below rather than on a timeout.
            await HealthTests.WaitForEventAsync(Factory.Logs, e => IsRequestLine(e) && Scalar(e, "RequestPath") is "/alerts" && StatusOf(e) is 400 or 500),
            await HealthTests.WaitForEventAsync(Factory.Logs, e => IsRequestLine(e) && Scalar(e, "RequestPath") is string path && path == $"/alerts/{id}/close" && StatusOf(e) is 400 or 500),
        };

        foreach (var line in lines)
        {
            Assert.Equal(400, StatusOf(line));
            Assert.Equal(LogEventLevel.Information, line.Level);
            Assert.Null(line.Exception);
        }

        var events = Factory.Logs.Events;
        Assert.DoesNotContain(events, e => e.Level >= LogEventLevel.Error);
        Assert.DoesNotContain(events, e => e.Exception is Microsoft.AspNetCore.Http.BadHttpRequestException or FluentValidation.ValidationException);
        Assert.DoesNotContain(events, e => CapturingSink.Everything(e).Contains(BadStatus, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(events, e => CapturingSink.Everything(e).Contains(ShortReason, StringComparison.OrdinalIgnoreCase));
    }

    private const string JwtRedactionMarker = "[jwt redacted]";

    private static bool IsRequestLine(SerilogEvent e) =>
        e.Properties.TryGetValue("SourceContext", out var context) && context.ToString().Contains("RequestLoggingMiddleware", StringComparison.Ordinal);

    private static int? StatusOf(SerilogEvent e) =>
        e.Properties.TryGetValue("StatusCode", out var status) && status is ScalarValue { Value: int code } ? code : null;

    private static object? Scalar(SerilogEvent e, string property) =>
        e.Properties.TryGetValue(property, out var value) && value is ScalarValue scalar ? scalar.Value : null;

    private static string Describe(SerilogEvent e) =>
        e.Level + " " + string.Join(", ", e.Properties.Keys.Order());
}
