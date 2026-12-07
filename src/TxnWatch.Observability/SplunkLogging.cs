using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using ILogger = Microsoft.Extensions.Logging.ILogger;
using Serilog;
using Serilog.Configuration;
using Serilog.Sinks.Splunk;

namespace TxnWatch.Observability;

/// <summary>Wiring for Splunk's HTTP Event Collector (HEC): the sink, its batching, and its TLS trust.</summary>
public static partial class SplunkLogging
{
    /// <summary>HEC's JSON event endpoint (one or more JSON envelopes per request).</summary>
    public const string EventEndpoint = "services/collector/event";

    /// <summary>
    /// Adds the HEC sink when <paramref name="settings"/> say it's on; otherwise nothing. The sink is a Serilog 4
    /// batching sink: events queue in memory (QueueLimit), go out every BufferingTimeLimit or BatchSizeLimit, and a
    /// failed batch is retried with backoff until RetryTimeLimit, then dropped. Failures go to SelfLog.
    /// </summary>
    public static LoggerConfiguration TxnWatchSplunk(this LoggerSinkConfiguration writeTo, SplunkSinkSettings settings, string service, string environment)
    {
        ArgumentNullException.ThrowIfNull(writeTo);
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.IsOn)
        {
            return writeTo.Logger(_ => { });
        }

        var o = settings.Options;
        var formatter = new HecEventFormatter(Environment.MachineName, service, environment, o.Index, o.SourceType);
        var sink = new EventCollectorSink(settings.Url!.ToString(), o.Token!, EventEndpoint, formatter, CreateSinkHandler(settings.TrustedCa, o.RequestTimeout));
        var batching = new BatchingOptions
        {
            BatchSizeLimit = o.BatchSizeLimit,
            BufferingTimeLimit = o.BufferingTimeLimit,
            QueueLimit = o.QueueLimit,
            RetryTimeLimit = o.RetryTimeLimit,
            EagerlyEmitFirstEvent = true,
        };

        // The sink masks account ids itself: a sub-logger with the masking enricher in front of it, so Splunk never
        // depends on the caller remembering the root logger's enricher (the formatter masks only Message and
        // Exception). The sub-logger gets a copy of each event, so masking twice changes nothing, and Verbose because a
        // sub-logger's own minimum level is Information: the root logger's level already decides what gets here.
        return writeTo.Logger(lc => lc
            .MinimumLevel.Verbose()
            .Enrich.With<AccountIdMaskingEnricher>()
            .WriteTo.Sink(sink, batching));
    }

    /// <summary>
    /// TLS is always verified, hostname included; nothing here can turn validation off. With a trusted CA file the
    /// chain must end at that CA and nothing else (not even the Windows store): a leaked dev CA key can fool only
    /// TxnWatch. Without one, the operating system's trust store applies: in production, the bank's PKI.
    /// </summary>
    public static SocketsHttpHandler CreateHandler(X509Certificate2? trustedCa)
    {
        var handler = new SocketsHttpHandler
        {
            // Splunk down shouldn't hold a batch for the default (unbounded) connect time.
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

        if (trustedCa is not null)
        {
            handler.SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = CreateChainPolicy(trustedCa) };
        }

        return handler;
    }

    /// <summary>
    /// The sink's handler: <see cref="CreateHandler"/>, with every request bounded by <paramref name="requestTimeout"/>
    /// (the connect timeout too, if it's shorter). Without it, an HEC endpoint that completes TLS and then never answers
    /// (a hung splunkd, a load balancer whose backend is gone) holds each batch for HttpClient's default 100 s, and
    /// <c>Log.CloseAndFlushAsync()</c> at the end of Program waits for the batch in flight and then tries once more:
    /// measured, more than 60 s before the process could exit. Logging must never slow the monitor, its shutdown
    /// included. With the timeout, a failed request is an ordinary failed batch: retried with backoff, or dropped
    /// at shutdown.
    /// </summary>
    internal static HttpMessageHandler CreateSinkHandler(X509Certificate2? trustedCa, TimeSpan requestTimeout)
    {
        var inner = CreateHandler(trustedCa);
        if (requestTimeout < inner.ConnectTimeout)
        {
            inner.ConnectTimeout = requestTimeout;
        }

        return new RequestTimeoutHandler(requestTimeout) { InnerHandler = inner };
    }

    /// <summary>
    /// Trust exactly one root. Revocation isn't checked: the dev CA publishes no CRL (simplification, dev CA only;
    /// the OS-store path keeps the default online revocation check).
    /// </summary>
    public static X509ChainPolicy CreateChainPolicy(X509Certificate2 trustedCa)
    {
        ArgumentNullException.ThrowIfNull(trustedCa);

        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
        };
        policy.CustomTrustStore.Add(trustedCa);
        return policy;
    }

    /// <summary>One line at startup saying where logs go, or why they don't go to Splunk.</summary>
    public static void LogDecision(ILogger logger, SplunkSinkSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.IsOn)
        {
            var url = WithoutCredentials(settings.Url!, includePath: true);
            var trust = settings.TrustedCa is null ? "the OS trust store" : "the dev CA only";
            LoggingOn(logger, url, settings.Options.Index, trust);
        }
        else
        {
            LoggingOff(logger, settings.IsMisconfigured ? LogLevel.Warning : LogLevel.Information, settings.OffReason ?? "unknown reason");
        }
    }

    /// <summary>
    /// A URL fit for a log line: scheme, host, port and (if asked) path, never user info or query. A configured
    /// <c>https://user:password@host</c> shouldn't reach the console or Splunk.
    /// </summary>
    internal static string WithoutCredentials(Uri uri, bool includePath)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var path = includePath && uri.AbsolutePath != "/" ? uri.AbsolutePath : string.Empty;
        return $"{uri.Scheme}://{uri.Authority}{path}";
    }

    [LoggerMessage(EventId = 9000, Level = LogLevel.Information, Message = "Splunk logging on: {SplunkUrl}, index {SplunkIndex}, TLS trusting {TlsTrust}")]
    private static partial void LoggingOn(ILogger logger, string splunkUrl, string splunkIndex, string tlsTrust);

    [LoggerMessage(EventId = 9001, Message = "Splunk logging off: {Reason}")]
    private static partial void LoggingOff(ILogger logger, LogLevel level, string reason);
}
