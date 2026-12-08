using Xunit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using Serilog.Events;
using SerilogEvent = Serilog.Events.LogEvent;
using ApiAssembly = TxnWatch.Api.Alerts.AlertsOptions;

namespace TxnWatch.IntegrationTests.Api;

/// <summary>
/// The API in-process (<c>WebApplicationFactory</c>), running Program's own wiring. What a test host changes:
/// <list type="bullet">
/// <item>Environment <c>Testing</c> by default: no user-secrets are read and no appsettings.Development.json, so no real
/// Entra IDs, no Splunk token, no developer database. Gate G10: the Splunk sink is off, asserted by
/// <see cref="AssertSplunkSinkIsOff"/> in every test class that starts a host.</item>
/// <item>Fixed fake tenant and client IDs, the test's own database, and a Splunk web address so alerts carry a link.</item>
/// <item>Unless <c>useRealMetadata</c>: the one fake-Entra override (<see cref="FakeEntra.TrustFakeEntraKey"/>).</item>
/// <item>The factory's type argument only names the assembly (content root, entry point). It is not <c>Program</c> because
/// the Generator and the Monitor expose an internal <c>Program</c> to this project too: <c>Program</c> would be ambiguous
/// (CS0433). Any public type of TxnWatch.Api does the same job.</item>
/// <item>A capturing Serilog sink in DI (Program's <c>ReadFrom.Services</c> picks it up), so tests can read every log event.</item>
/// </list>
/// </summary>
internal sealed class ApiFactory(
    string connectionString,
    string environment = "Testing",
    IReadOnlyDictionary<string, string?>? settings = null,
    bool useRealMetadata = false) : WebApplicationFactory<ApiAssembly>
{
    public const string SplunkWebUrl = "http://127.0.0.1:8000";

    static ApiFactory()
    {
        // Program reads the Splunk settings while it builds (before this factory's in-memory configuration is merged in), so
        // a host in Development, which also reads appsettings.Development.json (Splunk's address and CA) and this
        // machine's user-secrets (the HEC token), would turn the sink ON and ship test logs to a running Splunk. Environment
        // variables are read early and beat both files: a blank Url ("no Splunk:Url configured") keeps every test host's
        // sink off. One space, not an empty string: on Windows an empty value deletes the variable.
        Environment.SetEnvironmentVariable("Splunk__Url", " ");
        Environment.SetEnvironmentVariable("Splunk__Token", " ");
    }

    public CapturingSink Logs { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);

        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            var values = new Dictionary<string, string?>
            {
                ["Entra:TenantId"] = FakeEntra.TenantId,
                ["Entra:ApiClientId"] = FakeEntra.ApiClientId,
                ["Entra:DocsClientId"] = FakeEntra.DocsClientId,
                ["ConnectionStrings:TxnWatch"] = connectionString,
                ["Alerts:SplunkWebUrl"] = SplunkWebUrl,

                // No Splunk settings, ever: a blank Url turns the sink off ("no Splunk:Url configured"), whatever the
                // machine's user-secrets or environment hold (Development reads them).
                ["Splunk:Url"] = string.Empty,
                ["Splunk:Token"] = string.Empty,
                ["Splunk:TrustedCaFile"] = string.Empty,
            };

            foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
            {
                values[key] = value;
            }

            configuration.AddInMemoryCollection(values);
        });

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ILogEventSink>(Logs);
            if (!useRealMetadata)
            {
                services.TrustFakeEntraKey();
            }
        });
    }

    /// <summary>Gate G10: this host sends nothing to Splunk.</summary>
    public void AssertSplunkSinkIsOff()
    {
        var splunk = Services.GetRequiredService<TxnWatch.Observability.SplunkSinkSettings>();
        Assert.False(splunk.IsOn, "The Splunk sink is on in a test host (gate G10).");
    }
}

/// <summary>An in-memory Serilog sink: every event the host logged, as a real sink would receive it (after masking).</summary>
internal sealed class CapturingSink : ILogEventSink
{
    private readonly Lock gate = new();
    private readonly List<SerilogEvent> events = [];

    public IReadOnlyList<SerilogEvent> Events
    {
        get
        {
            lock (gate)
            {
                return [.. events];
            }
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            events.Clear();
        }
    }

    public void Emit(SerilogEvent logEvent)
    {
        lock (gate)
        {
            events.Add(logEvent);
        }
    }

    /// <summary>The event's whole text: rendered message, every property, and the exception. What a leak would show up in.</summary>
    public static string Everything(SerilogEvent logEvent)
    {
        var text = new System.Text.StringBuilder(logEvent.RenderMessage(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var property in logEvent.Properties)
        {
            text.Append(' ').Append(property.Key).Append('=').Append(property.Value.ToString());
        }

        if (logEvent.Exception is not null)
        {
            text.Append(' ').Append(logEvent.Exception);
        }

        return text.ToString();
    }

    public static int? EventId(SerilogEvent logEvent) =>
        logEvent.Properties.TryGetValue("EventId", out var value) && value is StructureValue structure
            && structure.Properties.FirstOrDefault(p => p.Name == "Id")?.Value is ScalarValue { Value: int id }
            ? id
            : null;
}
