using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Serilog;
using Serilog.Core;
using TxnWatch.Observability;

namespace TxnWatch.UnitTests.Observability;

/// <summary>
/// The rule: logging must never slow the monitor. These tests point the real Splunk wiring at HEC endpoints that
/// never answer (what a starting, overloaded or half-reachable Splunk can look like) and at a port where nothing
/// listens, and measure what a logging call and the shutdown flush pay for it.
/// </summary>
public sealed class SplunkSinkNeverBlocksTests : IClassFixture<HecTestCertificates>
{
    private const int Events = 5_000;

    // Short, so the class runs in seconds; production uses 10 s (Splunk:RequestTimeout). The bounds below scale with it.
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(1);

    // Generous on purpose: a busy CI runner can stall any thread for a few hundred ms (measured once: 537 ms for one
    // call with a full Docker stack on the build machine). What the tests guard against is a call that waits for
    // Splunk, which costs a request timeout per batch: 50 batches here, so 50 s, not a few.
    private static readonly TimeSpan TotalBound = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SlowestCallBound = TimeSpan.FromSeconds(2);

    private readonly HecTestCertificates certificates;

    public SplunkSinkNeverBlocksTests(HecTestCertificates certificates) => this.certificates = certificates;

    public enum Hang
    {
        /// <summary>Accepts TCP and never answers the TLS handshake.</summary>
        TlsHandshake,

        /// <summary>Completes TLS (with a certificate the client trusts), then never answers the HTTP request.</summary>
        HttpResponse,
    }

    [Theory]
    [InlineData(Hang.TlsHandshake)]
    [InlineData(Hang.HttpResponse)]
    public async Task LoggingCalls_DoNotWaitForAHungHecEndpoint(Hang hang)
    {
        using var endpoint = new HungEndpoint(hang == Hang.HttpResponse ? certificates.Server : null);
        await using var logger = CreateLogger(endpoint.Port, certificates.CaFile);

        // The first batch goes out at once (EagerlyEmitFirstEvent) and hangs on the endpoint.
        logger.Information("first");
        await endpoint.WaitUntilHungAsync(TimeSpan.FromSeconds(10));

        var (total, slowest) = LogMany(logger);

        Assert.True(total < TotalBound, $"{Events} logging calls took {total.TotalMilliseconds:0} ms with a hung HEC endpoint");
        Assert.True(slowest < SlowestCallBound, $"The slowest logging call took {slowest.TotalMilliseconds:0} ms");
    }

    [Fact]
    public async Task LoggingCalls_DoNotWaitForARefusedConnection()
    {
        await using var logger = CreateLogger(UnusedPort(), certificates.CaFile);
        logger.Information("first");

        var (total, slowest) = LogMany(logger);

        Assert.True(total < TotalBound, $"{Events} logging calls took {total.TotalMilliseconds:0} ms with nothing listening");
        Assert.True(slowest < SlowestCallBound, $"The slowest logging call took {slowest.TotalMilliseconds:0} ms");
    }

    [Theory]
    [InlineData(Hang.TlsHandshake)]
    [InlineData(Hang.HttpResponse)]
    public async Task Shutdown_IsBounded_WhenTheHecEndpointHangs(Hang hang)
    {
        using var endpoint = new HungEndpoint(hang == Hang.HttpResponse ? certificates.Server : null);
        var logger = CreateLogger(endpoint.Port, certificates.CaFile);
        logger.Information("first");
        await endpoint.WaitUntilHungAsync(TimeSpan.FromSeconds(10));
        LogMany(logger);

        // What Log.CloseAndFlushAsync does at the end of Program: wait for the batch in flight, then try the rest once
        // and drop it at the first failure. Each attempt is bounded by the request timeout, so two of them plus slack.
        // Without the timeout this measured 10 s (TLS hang: two 5 s connect timeouts) and more than 60 s (HTTP hang:
        // HttpClient's 100 s default).
        var bound = (2 * RequestTimeout) + TimeSpan.FromSeconds(3);
        var stopwatch = Stopwatch.StartNew();
        var dispose = logger.DisposeAsync().AsTask();
        var finished = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken));
        stopwatch.Stop();

        Assert.True(finished == dispose && stopwatch.Elapsed < bound,
            $"Shutdown took {(finished == dispose ? stopwatch.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : "more than 60")} s with a hung HEC endpoint ({hang}; bound {bound.TotalSeconds:0} s)");
    }

    private static Logger CreateLogger(int port, string caFile)
    {
        var settings = SplunkSinkSettings.Check(new SplunkOptions
        {
            Url = $"https://127.0.0.1:{port}",
            Token = "00000000-0000-0000-0000-000000000000",
            TrustedCaFile = caFile,
            QueueLimit = 1_000,
            BatchSizeLimit = 100,
            BufferingTimeLimit = TimeSpan.FromMilliseconds(20),
            RequestTimeout = RequestTimeout,
        }, AppContext.BaseDirectory);
        Assert.True(settings.IsOn, settings.OffReason);

        return new LoggerConfiguration()
            .MinimumLevel.Debug()
            .Enrich.With<AccountIdMaskingEnricher>()
            .WriteTo.TxnWatchSplunk(settings, "txnwatch-unit-test", "Test")
            .CreateLogger();
    }

    private static (TimeSpan Total, TimeSpan Slowest) LogMany(Logger logger)
    {
        var slowest = TimeSpan.Zero;
        var total = Stopwatch.StartNew();
        for (var i = 0; i < Events; i++)
        {
            var start = Stopwatch.GetTimestamp();
            logger.Debug("Processed {Number} for {AccountId}", i, "ACC-000042");
            var elapsed = Stopwatch.GetElapsedTime(start);
            if (elapsed > slowest)
            {
                slowest = elapsed;
            }
        }

        return (total.Elapsed, slowest);
    }

    private static int UnusedPort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    /// <summary>Accepts TCP connections and then goes silent, before or after the TLS handshake.</summary>
    private sealed class HungEndpoint : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2? serverCertificate;
        private readonly List<IDisposable> held = [];
        private readonly CancellationTokenSource stop = new();
        private readonly Task acceptLoop;
        private int hung;

        public HungEndpoint(X509Certificate2? serverCertificate)
        {
            this.serverCertificate = serverCertificate;
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            acceptLoop = AcceptAsync();
        }

        public int Port { get; }

        public async Task WaitUntilHungAsync(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (Volatile.Read(ref hung) == 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "The sink never reached the hung HEC endpoint");
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
        }

        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
            lock (held)
            {
                foreach (var item in held)
                {
                    item.Dispose();
                }
            }

            try
            {
                acceptLoop.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
                // The listener was stopped under the pending accept.
            }

            stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                var socket = await listener.AcceptSocketAsync(stop.Token);
                lock (held)
                {
                    held.Add(socket);
                }

                if (serverCertificate is null)
                {
                    Interlocked.Exchange(ref hung, 1);
                    continue;
                }

                _ = HandshakeThenHangAsync(socket);
            }
        }

        private async Task HandshakeThenHangAsync(Socket socket)
        {
            var tls = new SslStream(new NetworkStream(socket, ownsSocket: false));
            lock (held)
            {
                held.Add(tls);
            }

            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = serverCertificate }, stop.Token);
                Interlocked.Exchange(ref hung, 1);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or AuthenticationException)
            {
                // The client gave up (timeout) or the test ended.
            }
        }
    }
}
