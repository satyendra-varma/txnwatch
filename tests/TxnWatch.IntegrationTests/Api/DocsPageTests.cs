using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TxnWatch.IntegrationTests.Api;

/// <summary>
/// The docs page (OpenAPI document, Scalar, favicon) exists in Development only, and is anonymous there because the page
/// that gets you a token can't need one. Every other environment answers 404: the document describes the whole API.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DocsPageTests(ApiFixture fixture) : ApiTestBase(fixture), IClassFixture<ApiFixture>
{
    private const string TenantLogin = $"https://login.microsoftonline.com/{FakeEntra.TenantId}/oauth2/v2.0";

    private async Task<ApiFactory> HostAsync(string environment)
    {
        var database = await NewDatabaseAsync(migrate: true);
        var factory = new ApiFactory(database.ConnectionString, environment);
        factory.AssertSplunkSinkIsOff();
        return factory;
    }

    [Fact]
    public async Task InDevelopment_TheOpenApiDocument_IsAnonymous_AndDescribesTheEntraSignIn()
    {
        await using var factory = await HostAsync("Development");
        using var client = factory.CreateClient();

        var response = await GetAsync(client, "/openapi/v1.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var document = await ReadJsonAsync(response);
        var scheme = document.GetProperty("components").GetProperty("securitySchemes").GetProperty("Entra");
        Assert.Equal("oauth2", scheme.GetProperty("type").GetString());

        var flow = scheme.GetProperty("flows").GetProperty("authorizationCode");
        Assert.Equal($"{TenantLogin}/authorize", flow.GetProperty("authorizationUrl").GetString());
        Assert.Equal($"{TenantLogin}/token", flow.GetProperty("tokenUrl").GetString());
        Assert.Equal(
            [$"api://{FakeEntra.ApiClientId}/Alerts.Access", "openid", "profile"],
            flow.GetProperty("scopes").EnumerateObject().Select(p => p.Name).Order());

        // No implicit, password or client-credentials flow: code + PKCE only.
        Assert.Equal(["authorizationCode"], scheme.GetProperty("flows").EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task InDevelopment_EveryAlertOperation_AsksForTheEntraScheme()
    {
        await using var factory = await HostAsync("Development");
        using var client = factory.CreateClient();

        var document = await ReadJsonAsync(await GetAsync(client, "/openapi/v1.json"));

        var paths = document.GetProperty("paths");
        foreach (var (path, method) in new[] { ("/alerts", "get"), ("/alerts/{id}", "get"), ("/alerts/{id}/close", "post") })
        {
            var security = paths.GetProperty(path).GetProperty(method).GetProperty("security");
            Assert.Contains(security.EnumerateArray(), requirement => requirement.TryGetProperty("Entra", out _));
        }
    }

    [Fact]
    public async Task InDevelopment_TheDocsPageAndTheFavicon_AreAnonymous()
    {
        await using var factory = await HostAsync("Development");
        using var client = factory.CreateClient();

        var page = await GetAsync(client, "/scalar/v1");
        var favicon = await GetAsync(client, "/favicon.ico");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.NoContent, favicon.StatusCode);
    }

    [Fact]
    public async Task InDevelopment_TheApiItself_StillNeedsAToken()
    {
        await using var factory = await HostAsync("Development");
        using var client = factory.CreateClient();

        await AssertUnauthorizedAsync(await GetAsync(client, "/alerts"));
    }

    [Fact]
    public async Task InDevelopment_TheAnonymousEndpoints_AreHealthAndTheDocsPageOnly()
    {
        await using var factory = await HostAsync("Development");

        var anonymous = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            .Select(e => e.RoutePattern.RawText!)
            .ToList();

        Assert.All(anonymous, path => Assert.True(
            path.StartsWith("/health/", StringComparison.Ordinal)
                || path.StartsWith("/openapi/", StringComparison.Ordinal)
                || path.StartsWith("/scalar", StringComparison.Ordinal)
                || path == "/favicon.ico",
            $"Unexpected anonymous endpoint {path}."));
        Assert.Contains("/favicon.ico", anonymous);
        Assert.Contains(anonymous, path => path.StartsWith("/openapi/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InDevelopment_AChallenge_ExplainsWhichCheckFailed()
    {
        // IncludeErrorDetails is on in Development only (the learning environment).
        await using var factory = await HostAsync("Development");
        using var client = factory.CreateClient();
        var token = FakeToken.Reviewer();
        token.Audience = "f0000000-0000-4000-8000-0000000000ff";

        var response = await GetAsync(client, "/alerts", token.Build());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("invalid_token", response.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Testing")]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task OutsideDevelopment_TheDocsAreNotThere_NotEvenForASignedInUser(string environment)
    {
        // Nothing is mapped: with a token the answer is 404. Without one it is 401, because the fallback policy also covers
        // a URL no endpoint matches: an anonymous caller can't even tell the docs page doesn't exist. Never 200.
        await using var factory = await HostAsync(environment);
        using var client = factory.CreateClient();
        var reader = FakeToken.Reader().Build();

        foreach (var path in new[] { "/openapi/v1.json", "/scalar/v1", "/favicon.ico" })
        {
            var anonymous = await GetAsync(client, path);
            var signedIn = await GetAsync(client, path, reader);

            Assert.True(anonymous.StatusCode == HttpStatusCode.Unauthorized, $"{path} answered {(int)anonymous.StatusCode} anonymously in {environment}.");
            Assert.True(signedIn.StatusCode == HttpStatusCode.NotFound, $"{path} answered {(int)signedIn.StatusCode} to a reader in {environment}.");
        }
    }
}
