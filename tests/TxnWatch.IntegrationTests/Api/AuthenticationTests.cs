using System.Net;
using Xunit;

namespace TxnWatch.IntegrationTests.Api;

/// <summary>
/// 401: every way a bearer token can be wrong, through the real validator (production audience, issuer, lifetime and
/// algorithm rules; only the source of the signing key is the fake). Each one is a challenge
/// (<c>WWW-Authenticate: Bearer</c>) with a problem+json body, and none of them says why in the header.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AuthenticationTests(ApiFixture fixture) : ApiTestBase(fixture), IClassFixture<ApiFixture>
{
    private static readonly string[] RejectedKinds =
    [
        nameof(FakeToken.Audience),
        "AudienceAsApiUri",
        "OtherTenantIssuer",
        "V1Issuer",
        "ExpiredBeyondSkew",
        "NotYetValid",
        "OtherKey",
        "Hs256",
        "AlgNone",
        "NoExpiration",
        "NoIssuer",
        "NoAudience",
    ];

    public static TheoryData<string> Rejected() => [.. RejectedKinds];

    private static FakeToken Reviewer() => FakeToken.Reviewer();

    private static FakeToken Broken(string kind)
    {
        var token = Reviewer();
        switch (kind)
        {
            case nameof(FakeToken.Audience):
                token.Audience = "f0000000-0000-4000-8000-0000000000ff";
                break;
            case "AudienceAsApiUri":
                // A v1 token's aud: api://<id>. The API accepts the bare client id only.
                token.Audience = $"api://{FakeEntra.ApiClientId}";
                break;
            case "OtherTenantIssuer":
                token.Issuer = $"https://login.microsoftonline.com/{FakeEntra.OtherTenantId}/v2.0";
                token.TenantId = FakeEntra.OtherTenantId;
                break;
            case "V1Issuer":
                token.Issuer = $"https://sts.windows.net/{FakeEntra.TenantId}/";
                token.Version = "1.0";
                break;
            case "ExpiredBeyondSkew":
                // Ten minutes ago: well past the 2-minute clock skew.
                token.IssuedAtSeconds = -1800;
                token.NotBeforeSeconds = -1800;
                token.ExpiresSeconds = -600;
                break;
            case "NotYetValid":
                token.IssuedAtSeconds = 0;
                token.NotBeforeSeconds = 600;
                token.ExpiresSeconds = 4200;
                break;
            case "OtherKey":
                token.Signing = Signing.OtherKey;
                break;
            case "Hs256":
                token.Signing = Signing.Hs256;
                break;
            case "AlgNone":
                token.Signing = Signing.None;
                break;
            case "NoExpiration":
                token.ExpiresSeconds = null;
                break;
            case "NoIssuer":
                token.Issuer = null;
                break;
            case "NoAudience":
                token.Audience = null;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }

        return token;
    }

    [Fact]
    public async Task AValidToken_IsAccepted_SoTheFailuresBelowAreTheTokensFault()
    {
        using var client = Factory.CreateClient();

        var response = await GetAsync(client, "/alerts", Reviewer().Build());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task NoToken_Is401()
    {
        using var client = Factory.CreateClient();

        await AssertUnauthorizedAsync(await GetAsync(client, "/alerts"));
    }

    [Theory]
    [MemberData(nameof(Rejected))]
    public async Task ABrokenToken_Is401(string kind)
    {
        using var client = Factory.CreateClient();

        var response = await GetAsync(client, "/alerts", Broken(kind).Build());

        await AssertUnauthorizedAsync(response);
    }

    [Fact]
    public async Task ABrokenToken_IsRefusedOnEveryProtectedEndpoint()
    {
        using var client = Factory.CreateClient();
        var token = Broken("OtherKey").Build();
        var id = await Db.SeedAlertAsync();

        await AssertUnauthorizedAsync(await GetAsync(client, "/alerts", token));
        await AssertUnauthorizedAsync(await GetAsync(client, $"/alerts/{id}", token));
        await AssertUnauthorizedAsync(await CloseAsync(client, id, token));
        Assert.Equal(Domain.Rules.AlertStatus.Open, (await Db.ReadAlertAsync(id)).Status);
    }

    [Theory]
    [InlineData("not-a-jwt")]
    [InlineData("eyJhbGciOiJSUzI1NiJ9.e30")]
    [InlineData("a.b.c")]
    [InlineData("")]
    public async Task ATokenThatIsNotAJwt_Is401(string token)
    {
        using var client = Factory.CreateClient();

        await AssertUnauthorizedAsync(await GetAsync(client, "/alerts", token));
    }

    [Fact]
    public async Task AnotherAuthenticationScheme_Is401()
    {
        using var client = Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/alerts");
        request.Headers.TryAddWithoutValidation("Authorization", "Basic dXNlcjpwYXNz");

        await AssertUnauthorizedAsync(await client.SendAsync(request, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AValidTokenInTheQueryString_IsNotRead()
    {
        // Tokens in URLs end up in logs and browser history: only the Authorization header counts.
        using var client = Factory.CreateClient();

        var response = await GetAsync(client, $"/alerts?access_token={Reviewer().Build()}");

        await AssertUnauthorizedAsync(response);
    }

    [Fact]
    public async Task AnExpiredToken_JustInsideTheClockSkew_IsStillAccepted()
    {
        // The skew is 2 minutes (the library's default is 5): one minute past exp is inside it.
        using var client = Factory.CreateClient();
        var token = Reviewer();
        token.IssuedAtSeconds = -3600;
        token.NotBeforeSeconds = -3600;
        token.ExpiresSeconds = -60;

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "/alerts", token.Build())).StatusCode);
    }

    [Fact]
    public async Task ATokenNotYetValid_JustInsideTheClockSkew_IsAccepted()
    {
        using var client = Factory.CreateClient();
        var token = Reviewer();
        token.NotBeforeSeconds = 60;
        token.IssuedAtSeconds = 60;

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "/alerts", token.Build())).StatusCode);
    }

    [Fact]
    public async Task TheChallenge_DoesNotSayWhichCheckFailed()
    {
        // IncludeErrorDetails is on in Development only: elsewhere error_description would tell an attacker what to fix.
        using var client = Factory.CreateClient();

        var response = await GetAsync(client, "/alerts", Broken("Audience").Build());

        Assert.Equal("Bearer", response.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task TheProblemBody_NeverEchoesTheToken()
    {
        using var client = Factory.CreateClient();
        var token = Broken("OtherKey").Build();

        var response = await GetAsync(client, "/alerts", token);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain(token, body, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeToken.DistinctiveName, body, StringComparison.Ordinal);
    }
}
