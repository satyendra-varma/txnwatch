using System.Globalization;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Events;
using TxnWatch.Api;
using TxnWatch.Api.Alerts;
using TxnWatch.Api.Health;
using TxnWatch.Api.OpenApi;
using TxnWatch.Api.Security;
using TxnWatch.Observability;

// Bootstrap logger: catches failures before configuration is read (e.g. invalid appsettings).
Log.Logger = new LoggerConfiguration()
    .Enrich.With<AccountIdMaskingEnricher>()
    .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
    .CreateBootstrapLogger();

// The Splunk sink reports its own failures here: one stderr line a minute at most.
RateLimitedSelfLog.Enable();

try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.AddTxnWatchApi();

    var app = builder.Build();
    SplunkLogging.LogDecision(app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("TxnWatch.Observability"), app.Services.GetRequiredService<SplunkSinkSettings>());

    // The pipeline, outermost first. BUILD_NOTES "How one request flows through the API" walks through it.
    // 1. One log line per request with the status the client got: method, path (no query string), status, elapsed,
    //    UserOid. Outermost, so it sees the response after the exception handler has turned an exception into a 400 or
    //    a 500. Inside the handler it saw the exception itself and logged every 400 as "responded 500" at Error, with
    //    the exception's text (which can quote the bad input).
    app.UseSerilogRequestLogging(options =>
    {
        options.Logger = app.Services.GetRequiredService<Serilog.ILogger>();
        options.GetLevel = RequestLogging.GetLevel;
        options.EnrichDiagnosticContext = RequestLogging.Enrich;
    });

    // 2. Exceptions → Problem Details: a binding failure or a validation failure becomes a 400 naming the field;
    //    anything else a bare 500 (no exception text), logged once at Error by this middleware with its stack trace.
    app.UseExceptionHandler();

    // 3. A body-less 401, 403, 404 or 405 gets a Problem Details body.
    app.UseStatusCodePages();

    // 4. Routing picks the endpoint, so authorization knows its policy (or that it allows anonymous calls).
    app.UseRouting();

    // 5. Reads the bearer token and builds the user, or leaves the request anonymous. Never rejects anything itself.
    app.UseAuthentication();

    // 6. Checks the endpoint's policy, or the fallback policy. No valid token → 401 (a challenge, with WWW-Authenticate);
    //    a valid token without the scope or role → 403 (a forbid). Runs before the body is even read.
    app.UseAuthorization();

    // 7. The endpoints: bind, then a handler (behind its validation decorator).
    app.MapTxnWatchHealth();
    app.MapAlerts();
    if (app.Environment.IsDevelopment())
    {
        app.MapTxnWatchDocs();
    }

    await app.RunAsync();
    return 0;
}
catch (OptionsValidationException ex)
{
    Log.Fatal("Invalid configuration:{NewLine}  {Failures}", Environment.NewLine, string.Join(Environment.NewLine + "  ", ex.Failures));
    return 1;
}
#pragma warning disable CA1031 // Last-resort handler: log anything unexpected, then exit non-zero.
catch (Exception ex) when (ex is not HostAbortedException)
#pragma warning restore CA1031
{
    // HostAbortedException is WebApplicationFactory stopping Program after Build(): not a failure.
    Log.Fatal(ex, "API terminated unexpectedly");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

/// <summary>Public so the integration tests' <c>WebApplicationFactory&lt;Program&gt;</c> can start this host.</summary>
public partial class Program;
