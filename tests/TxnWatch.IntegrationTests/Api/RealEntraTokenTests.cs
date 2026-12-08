using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace TxnWatch.IntegrationTests.Api;

/// <summary>
/// The real thing, by hand: tokens a person pasted into environment variables, sent to the API they are running. Real Entra
/// can't be signed into automatically (the test users have MFA), so this test is opt-in and reports itself skipped when
/// either token is missing: <c>TXNWATCH_ENTRA_READER_TOKEN</c> and <c>TXNWATCH_ENTRA_REVIEWER_TOKEN</c>, a running API at
/// <c>TXNWATCH_API_URL</c> (default <c>https://localhost:7243</c>).
/// <para>
/// A token is a bearer credential: nothing here prints, logs or puts one in a message. Failures name the claims that matter
/// (<c>scp</c>, <c>roles</c>, the shape of <c>aud</c> and <c>iss</c>), never the token, an object id or a name. The token is
/// decoded WITHOUT validating it (reading the payload is not trusting it): only to explain a failure.
/// </para>
/// <para>
/// The dev certificate may not be trusted by this machine's store: a certificate error is accepted for a loopback address
/// only (<c>localhost</c>, <c>127.0.0.1</c>, <c>::1</c>), never for any other host.
/// </para>
/// </summary>
[Trait("Category", "RealEntra")]
public sealed class RealEntraTokenTests
{
    private const string ReaderVariable = "TXNWATCH_ENTRA_READER_TOKEN";
    private const string ReviewerVariable = "TXNWATCH_ENTRA_REVIEWER_TOKEN";
    private const string UrlVariable = "TXNWATCH_API_URL";
    private const string ValidBody = """{"outcome":"FalsePositive","reason":"Real-token check: a random id, nothing to close."}""";

    private sealed record RealEnvironment(Uri ApiUrl, string ReaderToken, string ReviewerToken)
    {
        public static RealEnvironment LoadOrSkip()
        {
            var reader = Environment.GetEnvironmentVariable(ReaderVariable);
            var reviewer = Environment.GetEnvironmentVariable(ReviewerVariable);
            Assert.SkipWhen(
                string.IsNullOrWhiteSpace(reader) || string.IsNullOrWhiteSpace(reviewer),
                $"Real Entra tokens: set {ReaderVariable} and {ReviewerVariable} (README, \"The alerts API (Milestone 4)\") with the API running.");

            var url = Environment.GetEnvironmentVariable(UrlVariable) is { Length: > 0 } custom ? custom : "https://localhost:7243";
            return new RealEnvironment(new Uri(url, UriKind.Absolute), reader!.Trim(), reviewer!.Trim());
        }

        public HttpClient CreateClient()
        {
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (request, _, _, errors) =>
                    errors == System.Net.Security.SslPolicyErrors.None || IsLoopback(request.RequestUri),
            };
            return new HttpClient(handler, disposeHandler: true) { BaseAddress = ApiUrl, Timeout = TimeSpan.FromSeconds(30) };
        }

        private static bool IsLoopback(Uri? uri) =>
            uri is not null && (uri.IsLoopback || uri.Host == "localhost");
    }

    [Fact]
    public async Task WithoutAToken_Is401()
    {
        var real = RealEnvironment.LoadOrSkip();
        using var client = real.CreateClient();

        var response = await SendAsync(client, HttpMethod.Get, "/alerts", token: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TheReader_CanList_ButCannotClose()
    {
        var real = RealEnvironment.LoadOrSkip();
        ExplainClaims("reader", real.ReaderToken, expectedRole: "Alerts.Reader");
        using var client = real.CreateClient();

        var list = await SendAsync(client, HttpMethod.Get, "/alerts", real.ReaderToken);
        var close = await SendAsync(client, HttpMethod.Post, $"/alerts/{Guid.NewGuid()}/close", real.ReaderToken, ValidBody);

        Assert.True(list.StatusCode == HttpStatusCode.OK, $"The reader's GET /alerts answered {(int)list.StatusCode}, expected 200.");
        Assert.True(close.StatusCode == HttpStatusCode.Forbidden, $"The reader's close answered {(int)close.StatusCode}, expected 403.");
    }

    [Fact]
    public async Task TheReviewer_CanList_AndPassesAuthorizationOnClose_ChangingNothing()
    {
        var real = RealEnvironment.LoadOrSkip();
        ExplainClaims("reviewer", real.ReviewerToken, expectedRole: "Alerts.Reviewer");
        using var client = real.CreateClient();

        var list = await SendAsync(client, HttpMethod.Get, "/alerts", real.ReviewerToken);
        // A random id: authorized and valid, so the handler answers 404 and no alert changes.
        var close = await SendAsync(client, HttpMethod.Post, $"/alerts/{Guid.NewGuid()}/close", real.ReviewerToken, ValidBody);

        Assert.True(list.StatusCode == HttpStatusCode.OK, $"The reviewer's GET /alerts answered {(int)list.StatusCode}, expected 200.");
        Assert.True(close.StatusCode == HttpStatusCode.NotFound, $"The reviewer's close of a random id answered {(int)close.StatusCode}, expected 404.");
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string? token, string? json = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Fails, readably and without a secret in the message, when the token isn't what the API expects: the audience's shape
    /// (a v2 token's is a bare GUID), the issuer's (v2 endpoint), the scope, the role, the expiry. Reads the payload only.
    /// </summary>
    private static void ExplainClaims(string who, string token, string expectedRole)
    {
        var parts = token.Split('.');
        Assert.True(parts.Length == 3, $"The {who} token isn't a JWT (expected three dot-separated parts).");

        JsonElement payload;
        try
        {
            using var document = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(parts[1]));
            payload = document.RootElement.Clone();
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            Assert.Fail($"The {who} token's payload can't be read ({ex.GetType().Name}).");
            return;
        }

        string? Text(string name) => payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        var problems = new List<string>();

        var audience = Text("aud");
        if (audience is null)
        {
            problems.Add("aud is missing");
        }
        else if (audience.StartsWith("api://", StringComparison.Ordinal))
        {
            problems.Add("aud is an api:// URI (a v1 token: set api.requestedAccessTokenVersion to 2 in the API's manifest)");
        }
        else if (!Guid.TryParse(audience, out _))
        {
            problems.Add("aud isn't the API's client id (a GUID): the token is for another resource");
        }

        var issuer = Text("iss");
        if (issuer is null)
        {
            problems.Add("iss is missing");
        }
        else if (issuer.Contains("sts.windows.net", StringComparison.Ordinal))
        {
            problems.Add("iss is a v1 issuer (sts.windows.net): the API accepts v2 tokens only");
        }
        else if (!issuer.EndsWith("/v2.0", StringComparison.Ordinal))
        {
            problems.Add("iss isn't a v2.0 issuer");
        }

        var scopes = (Text("scp") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!scopes.Contains("Alerts.Access", StringComparer.Ordinal))
        {
            problems.Add($"scp is [{string.Join(' ', scopes)}], expected it to contain Alerts.Access (an app-only token has no scp at all)");
        }

        var roles = payload.TryGetProperty("roles", out var rolesElement) && rolesElement.ValueKind == JsonValueKind.Array
            ? rolesElement.EnumerateArray().Select(r => r.GetString() ?? string.Empty).ToArray()
            : [];
        if (!roles.Contains(expectedRole, StringComparer.Ordinal))
        {
            problems.Add($"roles is [{string.Join(' ', roles)}], expected {expectedRole} (assign the user in the enterprise application's Users and groups)");
        }

        if (payload.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var expSeconds) && DateTimeOffset.FromUnixTimeSeconds(expSeconds) < DateTimeOffset.UtcNow)
        {
            problems.Add("the token has expired (they last 60 to 90 minutes: get a fresh one)");
        }

        Assert.True(problems.Count == 0, $"The {who} token isn't what the API expects: {string.Join("; ", problems)}.");
    }
}
