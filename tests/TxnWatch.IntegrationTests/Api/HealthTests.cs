using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Events;
using Xunit;

namespace TxnWatch.IntegrationTests.Api;

/// <summary>
/// Live and ready: anonymous, a bare <c>Healthy</c> or <c>Unhealthy</c>, never a detail. Ready includes the schema, because the
/// API never migrates. A database outage must not take liveness down with it (a restart wouldn't fix PostgreSQL).
/// </summary>
[Trait("Category", "Integration")]
public sealed class HealthTests(ApiFixture fixture) : ApiTestBase(fixture), IClassFixture<ApiFixture>
{
    private const string UnreachableDatabase = "Host=127.0.0.1;Port=1;Database=nope;Username=leaky-user;Password=leaky-password;Timeout=2;Command Timeout=2";

    private static async Task AssertBodyAsync(HttpResponseMessage response, HttpStatusCode status, string body)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(body, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task Probe_WithoutAToken_Is200_Healthy(string path)
    {
        using var client = Factory.CreateClient();

        await AssertBodyAsync(await GetAsync(client, path), HttpStatusCode.OK, "Healthy");
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task Probe_WithABadToken_IsStillAnswered(string path)
    {
        using var client = Factory.CreateClient();

        var response = await GetAsync(client, path, "not-a-jwt");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Ready_WithAnUnreachableDatabase_Is503_Unhealthy_WithoutDetails()
    {
        await using var factory = new ApiFactory(UnreachableDatabase);
        using var client = factory.CreateClient();

        var response = await GetAsync(client, "/health/ready");

        await AssertBodyAsync(response, HttpStatusCode.ServiceUnavailable, "Unhealthy");
        Assert.DoesNotContain("leaky", string.Join(' ', response.Headers.Select(h => string.Join(' ', h.Value))), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Live_WithAnUnreachableDatabase_StaysHealthy()
    {
        await using var factory = new ApiFactory(UnreachableDatabase);
        using var client = factory.CreateClient();

        await AssertBodyAsync(await GetAsync(client, "/health/live"), HttpStatusCode.OK, "Healthy");
    }

    [Fact]
    public async Task Ready_WhileMigrationsArePending_Is503_AndTheApiDoesNotMigrateByItself()
    {
        // An empty database: the schema is behind. The Monitor owns migrations; the API refuses traffic until they're applied.
        var empty = await NewDatabaseAsync(migrate: false);
        await using var factory = new ApiFactory(empty.ConnectionString);
        using var client = factory.CreateClient();

        var response = await GetAsync(client, "/health/ready");

        await AssertBodyAsync(response, HttpStatusCode.ServiceUnavailable, "Unhealthy");
        await using var db = empty.NewContext();
        Assert.Empty(await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken));
        Assert.NotEmpty(await db.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Ready_BecomesHealthy_OnceTheMonitorHasMigrated()
    {
        var database = await NewDatabaseAsync(migrate: false);
        await using var factory = new ApiFactory(database.ConnectionString);
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await GetAsync(client, "/health/ready")).StatusCode);

        await using (var db = database.NewContext())
        {
            await db.Database.MigrateAsync(TestContext.Current.CancellationToken); // the Monitor starts
        }

        await AssertBodyAsync(await GetAsync(client, "/health/ready"), HttpStatusCode.OK, "Healthy");
    }

    [Fact]
    public async Task StartingAgainstAMigratedDatabase_LogsTheLatestAppliedMigration()
    {
        // The startup line (EventId 4006), written by a hosted service shortly after start: a host of its own, to see the start.
        await using var factory = new ApiFactory(Db.ConnectionString);
        using var client = factory.CreateClient();

        var line = await WaitForEventAsync(factory.Logs, e => CapturingSink.EventId(e) == 4006);

        Assert.Contains("AddAlertReview", CapturingSink.Everything(line), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartingAgainstAnUnmigratedDatabase_WarnsWithTheFix_AndKeepsRunning()
    {
        var empty = await NewDatabaseAsync(migrate: false);
        await using var factory = new ApiFactory(empty.ConnectionString);
        using var client = factory.CreateClient();

        var warning = await WaitForEventAsync(factory.Logs, e => CapturingSink.EventId(e) == 4005);

        Assert.Equal(LogEventLevel.Warning, warning.Level);
        Assert.Contains("start the Monitor", CapturingSink.Everything(warning), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "/health/live")).StatusCode);
    }

    [Fact]
    public async Task HealthProbes_AreNotRequestLogged()
    {
        // Probes every few seconds (M6) would eat the Splunk licence: /health/* is logged at Verbose, below the minimum level.
        using var client = Factory.CreateClient();
        await GetAsync(client, "/health/live");
        await GetAsync(client, "/health/ready");
        await GetAsync(client, "/alerts"); // an ordinary request, logged after the probes

        await WaitForEventAsync(Factory.Logs, e => RequestPath(e) == "/alerts");

        Assert.DoesNotContain(Factory.Logs.Events, e => RequestPath(e)?.StartsWith("/health", StringComparison.Ordinal) == true);
    }

    private static string? RequestPath(Serilog.Events.LogEvent e) =>
        e.Properties.TryGetValue("RequestPath", out var path) && path is Serilog.Events.ScalarValue { Value: string text } ? text : null;

    internal static async Task<Serilog.Events.LogEvent> WaitForEventAsync(CapturingSink sink, Func<Serilog.Events.LogEvent, bool> match, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            if (sink.Events.FirstOrDefault(match) is { } found)
            {
                return found;
            }

            Assert.True(DateTime.UtcNow < deadline, $"No matching log event within {seconds} s. Events so far: {sink.Events.Count}.");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }
}

/// <summary>What a caller sees when PostgreSQL is down: a bare 500, and the exception only in the log.</summary>
[Trait("Category", "Integration")]
public sealed class ApiOutageTests(ApiFixture fixture) : ApiTestBase(fixture), IClassFixture<ApiFixture>
{
    private const string UnreachableDatabase = "Host=127.0.0.1;Port=1;Database=nope;Username=leaky-user;Password=leaky-password;Timeout=2;Command Timeout=2";

    [Fact]
    public async Task ADatabaseFailure_Is500_WithNoExceptionTextOutsideDevelopment()
    {
        await using var factory = new ApiFactory(UnreachableDatabase);
        using var client = factory.CreateClient();

        var response = await GetAsync(client, "/alerts", FakeToken.Reader().Build());

        var problem = await AssertProblemAsync(response, HttpStatusCode.InternalServerError);
        var body = problem.GetRawText();
        Assert.DoesNotContain("Npgsql", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("leaky", body, StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1", body, StringComparison.Ordinal);
        Assert.False(problem.TryGetProperty("detail", out _), "A 500 carries no detail.");
        Assert.False(problem.TryGetProperty("exception", out _));
    }

    [Fact]
    public async Task ADatabaseFailure_IsLoggedAsAnError_WithoutThePassword()
    {
        await using var factory = new ApiFactory(UnreachableDatabase);
        using var client = factory.CreateClient();

        await GetAsync(client, "/alerts", FakeToken.Reader().Build());

        var error = await HealthTests.WaitForEventAsync(factory.Logs, e => e.Level == LogEventLevel.Error && e.Exception is not null);
        Assert.DoesNotContain("leaky-password", CapturingSink.Everything(error), StringComparison.Ordinal);
    }
}
