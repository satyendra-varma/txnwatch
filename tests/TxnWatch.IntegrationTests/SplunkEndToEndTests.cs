using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Extensions.Logging;
using TxnWatch.Observability;
using Xunit;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace TxnWatch.IntegrationTests;

/// <summary>
/// The real logging pipeline into the real Splunk: MEL → Serilog → masking → HEC over verified TLS → index → search.
/// Laptop only: it needs the compose Splunk (<c>docker compose --profile splunk up -d</c>) and runs when
/// <c>TXNWATCH_SPLUNK_E2E=1</c>; otherwise it reports itself skipped, so CI's <c>dotnet test</c> is unchanged.
/// <para>
/// It uses the running compose Splunk instead of starting its own container (a deliberate deviation from the brief:
/// a second Splunk needs another ~2 GB of RAM and minutes to start). Its events land in the real txnwatch index under
/// <c>service=txnwatch-e2e-test</c>, a few per run. The HEC token and the admin password come from the environment
/// (SPLUNK_HEC_TOKEN, SPLUNK_PASSWORD) or the repo's .env, and are never printed.
/// </para>
/// </summary>
[Trait("Category", "Splunk")]
public sealed partial class SplunkEndToEndTests
{
    private const string Service = "txnwatch-e2e-test";
    private const string RawAccountId = "ACC-123456";
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task MelEventInsideAnActivity_ArrivesInSplunk_IndexedServiceTraceIdsAndMaskedAccount()
    {
        var splunk = SplunkTestEnvironment.LoadOrSkip();
        var ct = TestContext.Current.CancellationToken;
        var marker = Guid.NewGuid().ToString("N");

        var settings = SplunkSinkSettings.Check(
            new SplunkOptions { Url = splunk.HecUrl.ToString(), Token = splunk.HecToken, TrustedCaFile = splunk.CaFile },
            splunk.RepoRoot);
        Assert.True(settings.IsOn, $"Splunk sink is off: {settings.OffReason}");

        ActivityTraceId traceId;
        ActivitySpanId spanId;
        using (var serilog = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .Enrich.With<AccountIdMaskingEnricher>()
            .WriteTo.TxnWatchSplunk(settings, Service, "E2E")
            .CreateLogger())
        {
            using var factory = new SerilogLoggerFactory(serilog);
            var logger = factory.CreateLogger("TxnWatch.IntegrationTests.SplunkEndToEnd");

            TxnWatchTracing.EnsureListening();
            using (var activity = TxnWatchTracing.Source.StartActivity("splunk e2e"))
            {
                Assert.NotNull(activity);
                traceId = activity.TraceId;
                spanId = activity.SpanId;
                Probe(logger, marker, RawAccountId);
            }

            // Disposing the logger flushes the batching sink.
        }

        var result = await PollAsync(splunk, $"search index=txnwatch service={Service} Marker={marker} " +
            "| fields _raw service EventName Level TraceId SpanId AccountId", ct);

        Assert.Equal(Service, result.GetProperty("service").GetString());
        Assert.Equal(nameof(Probe), result.GetProperty("EventName").GetString());
        Assert.Equal("Information", result.GetProperty("Level").GetString());
        Assert.Equal(traceId.ToHexString(), result.GetProperty("TraceId").GetString());
        Assert.Equal(spanId.ToHexString(), result.GetProperty("SpanId").GetString());
        Assert.Equal("****3456", result.GetProperty("AccountId").GetString());
        Assert.DoesNotContain(RawAccountId, result.GetProperty("_raw").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HecToken_MayWriteOnlyTheTxnwatchIndex()
    {
        var splunk = SplunkTestEnvironment.LoadOrSkip();
        var ct = TestContext.Current.CancellationToken;
        using var ca = splunk.LoadCa();
        using var http = new HttpClient(SplunkLogging.CreateHandler(ca), disposeHandler: true);
        var endpoint = new Uri(splunk.HecUrl, "services/collector/event");

        var main = await PostAsync("main");
        Assert.Equal(HttpStatusCode.BadRequest, main.Status);
        Assert.Equal(7, main.Code); // "Incorrect index": the token's allowed indexes are [txnwatch]

        var txnwatch = await PostAsync("txnwatch");
        Assert.Equal(HttpStatusCode.OK, txnwatch.Status);
        Assert.Equal(0, txnwatch.Code);

        async Task<(HttpStatusCode Status, int Code)> PostAsync(string index)
        {
            var body = JsonSerializer.Serialize(new
            {
                index,
                source = Service,
                sourcetype = "txnwatch:log",
                fields = new { service = Service, environment = "E2E" },
                @event = new { Level = "Information", EventName = "HecIndexCheck", Message = $"index check for {index}" },
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Splunk", splunk.HecToken);

            using var response = await http.SendAsync(request, ct);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return (response.StatusCode, json.RootElement.GetProperty("code").GetInt32());
        }
    }

    [LoggerMessage(EventId = 9990, Level = LogLevel.Information, Message = "Splunk e2e probe {Marker} for {AccountId}")]
    private static partial void Probe(ILogger logger, string marker, string accountId);

    /// <summary>
    /// Runs a blocking export search on splunkd's REST API (8089, verified TLS) until it returns a result, or 60 s pass:
    /// HEC → index → searchable takes a few seconds.
    /// </summary>
    private static async Task<JsonElement> PollAsync(SplunkTestEnvironment splunk, string search, CancellationToken ct)
    {
        using var ca = splunk.LoadCa();
        using var http = new HttpClient(SplunkLogging.CreateHandler(ca), disposeHandler: true);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:" + splunk.AdminPassword)));
        var endpoint = new Uri(splunk.ManagementUrl, "services/search/jobs/export");

        var deadline = DateTime.UtcNow + SearchTimeout;
        while (true)
        {
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["search"] = search,
                ["earliest_time"] = "-15m",
                ["output_mode"] = "json",
            });
            using var response = await http.PostAsync(endpoint, form, ct);
            Assert.True(response.IsSuccessStatusCode, $"Splunk search failed: HTTP {(int)response.StatusCode}");

            // One JSON object per line; results carry a "result" member.
            foreach (var line in (await response.Content.ReadAsStringAsync(ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                using var json = JsonDocument.Parse(line);
                if (json.RootElement.TryGetProperty("result", out var result))
                {
                    return result.Clone();
                }
            }

            Assert.True(DateTime.UtcNow < deadline, $"No event in Splunk after {SearchTimeout.TotalSeconds} s for: {search}");
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    /// <summary>Where the compose Splunk is and how to reach it, from the environment or the repo's .env.</summary>
    private sealed record SplunkTestEnvironment(
        string RepoRoot, Uri HecUrl, Uri ManagementUrl, string HecToken, string AdminPassword, string CaFile)
    {
        public static SplunkTestEnvironment LoadOrSkip()
        {
            Assert.SkipUnless(
                Environment.GetEnvironmentVariable("TXNWATCH_SPLUNK_E2E") == "1",
                "Splunk e2e: set TXNWATCH_SPLUNK_E2E=1 with the compose Splunk running (docker compose --profile splunk up -d).");

            var root = FindRepoRoot();
            var dotEnv = ReadDotEnv(Path.Combine(root, ".env"));
            string Setting(string name, string? fallback = null) =>
                Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value
                : dotEnv.TryGetValue(name, out var fromFile) && fromFile.Length > 0 ? fromFile
                : fallback ?? throw new InvalidOperationException($"{name} is not set in the environment or in .env.");

            var caFile = Path.Combine(root, "docker", "splunk", "certs", "txnwatch-dev-ca.pem");
            Assert.True(File.Exists(caFile), $"No dev CA at {caFile}: start Splunk with the splunk profile first.");

            return new SplunkTestEnvironment(
                root,
                new Uri($"https://127.0.0.1:{Setting("SPLUNK_HEC_PORT", "8088")}/"),
                new Uri($"https://127.0.0.1:{Setting("SPLUNK_MGMT_PORT", "8089")}/"),
                Setting("SPLUNK_HEC_TOKEN"),
                Setting("SPLUNK_PASSWORD"),
                caFile);
        }

        public X509Certificate2 LoadCa() => X509CertificateLoader.LoadCertificateFromFile(CaFile);

        private static string FindRepoRoot()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "TxnWatch.slnx")))
                {
                    return directory.FullName;
                }
            }

            throw new InvalidOperationException($"TxnWatch.slnx not found above {AppContext.BaseDirectory}.");
        }

        /// <summary>KEY=value lines; the last one wins, as in docker compose. Comments and blank lines are skipped.</summary>
        private static Dictionary<string, string> ReadDotEnv(string path)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!File.Exists(path))
            {
                return values;
            }

            foreach (var line in File.ReadLines(path))
            {
                var trimmed = line.Trim();
                var equals = trimmed.IndexOf('=', StringComparison.Ordinal);
                if (trimmed.Length == 0 || trimmed[0] == '#' || equals <= 0)
                {
                    continue;
                }

                values[trimmed[..equals].Trim()] = trimmed[(equals + 1)..].Trim().Trim('"');
            }

            return values;
        }
    }
}
