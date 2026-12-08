using System.Net;
using Xunit;

namespace TxnWatch.IntegrationTests.Api;

/// <summary>
/// 403: a valid token that may not do this. Authorization runs before the body is read, so the answer doesn't depend on
/// what was sent. And what a 403 must not do: change anything.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AuthorizationTests(ApiFixture fixture) : ApiTestBase(fixture), IClassFixture<ApiFixture>
{
    private static async Task AssertForbiddenAsync(HttpResponseMessage response)
    {
        await AssertProblemAsync(response, HttpStatusCode.Forbidden);
        Assert.Empty(response.Headers.WwwAuthenticate); // a forbid, not a challenge: signing in again won't help
    }

    [Fact]
    public async Task Close_ByAReader_Is403_AndChangesNothing()
    {
        using var client = Factory.CreateClient();
        var id = await Db.SeedAlertAsync();

        var response = await CloseAsync(client, id, FakeToken.Reader().Build());

        await AssertForbiddenAsync(response);
        Assert.Equal(Domain.Rules.AlertStatus.Open, (await Db.ReadAlertAsync(id)).Status);
    }

    [Theory]
    [InlineData("""{"outcome":"FalsePositive","reason":"Known payroll pattern for this employer."}""")]
    [InlineData("""{}""")]
    [InlineData("""{"closedBy":"someone"}""")]
    [InlineData("""not json at all""")]
    [InlineData("")]
    public async Task Close_ByAReader_Is403_WhateverTheBodySays(string body)
    {
        using var client = Factory.CreateClient();
        var id = await Db.SeedAlertAsync();

        var response = await CloseAsync(client, id, FakeToken.Reader().Build(), body);

        await AssertForbiddenAsync(response);
    }

    [Fact]
    public async Task Close_ByAReader_OfAnUnknownAlert_Is403_NotA404()
    {
        // A reader learns nothing about which ids exist from the close endpoint.
        using var client = Factory.CreateClient();

        await AssertForbiddenAsync(await CloseAsync(client, Guid.NewGuid(), FakeToken.Reader().Build()));
    }

    [Fact]
    public async Task AnAppOnlyToken_RolesButNoScope_Is403_OnEveryEndpoint()
    {
        // Client-credentials tokens carry roles but no scp: service-to-service isn't built, so the scope check refuses them.
        using var client = Factory.CreateClient();
        var id = await Db.SeedAlertAsync();
        var token = FakeToken.Reviewer();
        token.Scope = null;
        var jwt = token.Build();

        await AssertForbiddenAsync(await GetAsync(client, "/alerts", jwt));
        await AssertForbiddenAsync(await GetAsync(client, $"/alerts/{id}", jwt));
        await AssertForbiddenAsync(await CloseAsync(client, id, jwt));
        Assert.Equal(Domain.Rules.AlertStatus.Open, (await Db.ReadAlertAsync(id)).Status);
    }

    [Theory]
    [InlineData("openid profile")]
    [InlineData("Alerts.Access.Extra")]
    [InlineData("alerts.access")]
    [InlineData("")]
    public async Task ATokenWithoutTheAlertsScope_Is403(string scope)
    {
        using var client = Factory.CreateClient();
        var token = FakeToken.Reviewer();
        token.Scope = scope;

        await AssertForbiddenAsync(await GetAsync(client, "/alerts", token.Build()));
    }

    [Fact]
    public async Task ATokenWithTheAlertsScopeAmongOthers_IsAccepted()
    {
        using var client = Factory.CreateClient();
        var token = FakeToken.Reader();
        token.Scope = "openid Alerts.Access profile";

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "/alerts", token.Build())).StatusCode);
    }

    [Fact]
    public async Task ATokenWithoutAnyRole_Is403_OnEveryEndpoint()
    {
        // Signed in, right scope, but "Assignment required" is the backstop and the role policy is the second wall.
        using var client = Factory.CreateClient();
        var id = await Db.SeedAlertAsync();
        var token = FakeToken.Reader();
        token.Roles = [];
        var jwt = token.Build();

        await AssertForbiddenAsync(await GetAsync(client, "/alerts", jwt));
        await AssertForbiddenAsync(await GetAsync(client, $"/alerts/{id}", jwt));
        await AssertForbiddenAsync(await CloseAsync(client, id, jwt));
    }

    [Theory]
    [InlineData("Alerts.Admin")]
    [InlineData("alerts.reviewer")]
    [InlineData("Reviewer")]
    public async Task ATokenWithAnUnknownRole_Is403(string role)
    {
        using var client = Factory.CreateClient();
        var token = FakeToken.Reader();
        token.Roles = [role];

        await AssertForbiddenAsync(await GetAsync(client, "/alerts", token.Build()));
    }

    [Fact]
    public async Task AReviewerTokenWithoutAnOid_IsRefusedByTheCloseEndpoint_With403_AndChangesNothing()
    {
        using var client = Factory.CreateClient();
        var id = await Db.SeedAlertAsync();
        var token = FakeToken.Reviewer();
        token.Oid = null;

        var response = await CloseAsync(client, id, token.Build());

        var problem = await AssertProblemAsync(response, HttpStatusCode.Forbidden);
        Assert.Contains("object id", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(Domain.Rules.AlertStatus.Open, (await Db.ReadAlertAsync(id)).Status);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("")]
    public async Task AReviewerTokenWithAnInvalidOid_IsRefusedByTheCloseEndpoint(string oid)
    {
        using var client = Factory.CreateClient();
        var id = await Db.SeedAlertAsync();
        var token = FakeToken.Reviewer();
        token.Oid = oid;

        await AssertProblemAsync(await CloseAsync(client, id, token.Build()), HttpStatusCode.Forbidden);
        Assert.Equal(Domain.Rules.AlertStatus.Open, (await Db.ReadAlertAsync(id)).Status);
    }

    [Fact]
    public async Task AReaderTokenWithoutAnOid_CanStillRead()
    {
        // Reading records nobody: no oid needed.
        using var client = Factory.CreateClient();
        var token = FakeToken.Reader();
        token.Oid = null;

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "/alerts", token.Build())).StatusCode);
    }

    [Fact]
    public async Task Reader_And_Reviewer_CanBothList_AndGet()
    {
        using var client = Factory.CreateClient();
        var id = await Db.SeedAlertAsync();

        foreach (var token in new[] { FakeToken.Reader().Build(), FakeToken.Reviewer().Build() })
        {
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "/alerts", token)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, $"/alerts/{id}", token)).StatusCode);
        }
    }
}
