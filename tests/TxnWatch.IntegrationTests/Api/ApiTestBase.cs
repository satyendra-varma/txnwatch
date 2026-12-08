using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Xunit;

namespace TxnWatch.IntegrationTests.Api;

/// <summary>
/// What every API test class shares: its class fixture's migrated database and API host (<see cref="ApiFixture"/>), reset
/// before each test, plus the request and Problem Details helpers. A test that needs another host (Development, Production,
/// a bad connection string) builds it itself, with a database from <see cref="NewDatabaseAsync"/>.
/// </summary>
public abstract class ApiTestBase(ApiFixture fixture) : IAsyncLifetime
{
    private readonly List<ApiDatabase> databases = [];

    internal ApiDatabase Db => fixture.Db;

    internal ApiFactory Factory => fixture.Factory;

    public async ValueTask InitializeAsync() => await fixture.ResetAsync();

    public ValueTask DisposeAsync()
    {
        foreach (var created in databases)
        {
            created.ClearPool();
        }

        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    /// <summary>Another database of this test's own (its pool cleared when the test ends), migrated or not.</summary>
    internal async Task<ApiDatabase> NewDatabaseAsync(bool migrate)
    {
        var created = await ApiDatabase.CreateAsync(fixture.Infrastructure.SharedPostgres, migrate, TestContext.Current.CancellationToken);
        databases.Add(created);
        return created;
    }

    internal Testcontainers.PostgreSql.PostgreSqlContainer Postgres => fixture.Infrastructure.SharedPostgres;

    internal static HttpRequestMessage Request(HttpMethod method, string url, string? token = null, string? rawJson = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (rawJson is not null)
        {
            request.Content = new StringContent(rawJson, Encoding.UTF8, "application/json");
        }

        return request;
    }

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, string? token = null, string? rawJson = null)
    {
        using var request = Request(method, url, token, rawJson);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    internal static Task<HttpResponseMessage> GetAsync(HttpClient client, string url, string? token = null) =>
        SendAsync(client, HttpMethod.Get, url, token);

    internal static Task<HttpResponseMessage> CloseAsync(HttpClient client, Guid alertId, string? token, string? rawJson = null) =>
        SendAsync(client, HttpMethod.Post, $"/alerts/{alertId}/close", token, rawJson ?? ValidCloseBody);

    public const string ValidCloseBody = """{"outcome":"FalsePositive","reason":"Known payroll pattern for this employer."}""";

    internal static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    /// <summary>The response is an RFC 9457 body of this status: <c>application/problem+json</c> with <c>status</c> and a <c>traceId</c>.</summary>
    internal static async Task<JsonElement> AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var problem = await ReadJsonAsync(response);
        Assert.Equal((int)status, problem.GetProperty("status").GetInt32());
        Assert.True(problem.TryGetProperty("traceId", out _), "A Problem Details body carries traceId.");
        return problem;
    }

    /// <summary>401: a challenge (<c>WWW-Authenticate: Bearer</c>) with a problem+json body.</summary>
    internal static async Task AssertUnauthorizedAsync(HttpResponseMessage response)
    {
        await AssertProblemAsync(response, HttpStatusCode.Unauthorized);
        Assert.Contains(response.Headers.WwwAuthenticate, h => h.Scheme == "Bearer");
    }

    /// <summary>The field names a 400's <c>errors</c> object lists.</summary>
    internal static async Task<string[]> ErrorFieldsAsync(HttpResponseMessage response)
    {
        var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest);
        return [.. problem.GetProperty("errors").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];
    }
}
