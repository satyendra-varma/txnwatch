using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Serilog;
using TxnWatch.Observability;

namespace TxnWatch.UnitTests.Observability;

/// <summary>
/// The HEC connection end to end against a local HTTPS endpoint: the hostname is checked even though the chain policy
/// trusts one custom root, and what reaches HEC is masked whether or not the host remembered the root enricher.
/// </summary>
public sealed class HecTlsAndMaskingTests : IClassFixture<HecTestCertificates>
{
    private readonly HecTestCertificates certificates;

    public HecTlsAndMaskingTests(HecTestCertificates certificates) => this.certificates = certificates;

    [Fact]
    public async Task TheDevCa_IsTrusted_ForACertificateIssuedForTheHost()
    {
        using var server = new HecTestServer(certificates.Server);
        using var trustedCa = LoadCaFile();
        using var client = new HttpClient(SplunkLogging.CreateHandler(trustedCa));

        using var response = await client.PostAsync(new Uri(server.Url, SplunkLogging.EventEndpoint), new StringContent("{}"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["{}"], server.Bodies);
    }

    [Fact]
    public async Task ACertificateFromTheTrustedCa_IssuedForAnotherHost_IsRefused()
    {
        using var trustedCa = LoadCaFile();

        // Trust isn't what fails here: the chain ends at the CA the sink trusts.
        using (var chain = new X509Chain { ChainPolicy = SplunkLogging.CreateChainPolicy(trustedCa) })
        {
            Assert.True(chain.Build(certificates.WrongHostServer), "The wrong-host certificate should chain to the trusted CA");
        }

        using var server = new HecTestServer(certificates.WrongHostServer);
        using var client = new HttpClient(SplunkLogging.CreateHandler(trustedCa));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.PostAsync(new Uri(server.Url, SplunkLogging.EventEndpoint), new StringContent("{}"), TestContext.Current.CancellationToken));

        var refused = Assert.IsType<AuthenticationException>(ex.InnerException);
        Assert.Contains("RemoteCertificateNameMismatch", refused.Message, StringComparison.Ordinal);
        Assert.Empty(server.Bodies);
    }

    [Fact]
    public async Task TheSplunkSink_MasksAccountIds_WithoutTheRootLoggersEnricher()
    {
        using var server = new HecTestServer(certificates.Server);
        var settings = SplunkSinkSettings.Check(new SplunkOptions
        {
            Url = $"https://127.0.0.1:{server.Port}",
            Token = "00000000-0000-0000-0000-000000000000",
            TrustedCaFile = certificates.CaFile,
            BufferingTimeLimit = TimeSpan.FromMilliseconds(50),
            RequestTimeout = TimeSpan.FromSeconds(5),
        }, AppContext.BaseDirectory);
        Assert.True(settings.IsOn, settings.OffReason);

        // No AccountIdMaskingEnricher on the root logger, on purpose: a host that forgot it.
        var otherSink = new CapturingSink();
        var logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(otherSink)
            .WriteTo.TxnWatchSplunk(settings, "txnwatch-unit-test", "Test")
            .CreateLogger();

        logger.Debug("Scored {AccountId} and {accountId}: {Note}", "ACC-000042", "CUST-991234", "the parser said INJ-0123456789 differs");
        logger.Information("Payment {@Payment}", new { AccountId = "DEMO-ABCDEF0123", Amount = 12.5m });
        await logger.DisposeAsync();

        var sent = string.Concat(server.Bodies);

        // The Debug event arrived: the sink's sub-logger doesn't cut at its default minimum level (Information).
        Assert.Contains("Scored", sent, StringComparison.Ordinal);
        Assert.Contains("Payment", sent, StringComparison.Ordinal);
        foreach (var raw in new[] { "ACC-000042", "CUST-991234", "INJ-0123456789", "DEMO-ABCDEF0123" })
        {
            Assert.DoesNotContain(raw, sent, StringComparison.Ordinal);
        }

        foreach (var masked in new[] { "****0042", "****1234", "****6789", "****0123" })
        {
            Assert.Contains(masked, sent, StringComparison.Ordinal);
        }

        // The sink masked its own copy: other sinks get the event as the root logger made it, so the console still
        // needs the root enricher (which both Programs add).
        Assert.Contains("ACC-000042", otherSink.Events[0].Properties["AccountId"].ToString(), StringComparison.Ordinal);
    }

    private X509Certificate2 LoadCaFile() => X509CertificateLoader.LoadCertificateFromFile(certificates.CaFile);
}
