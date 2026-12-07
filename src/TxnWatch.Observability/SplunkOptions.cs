using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;

namespace TxnWatch.Observability;

/// <summary>
/// Section <c>Splunk</c>. The base appsettings.json has no Url, so logging to Splunk is off unless an environment
/// turns it on (appsettings.Development.json does). The token is never in an appsettings file: user-secrets in
/// Development, the <c>Splunk__Token</c> environment variable elsewhere (a vault in production).
/// </summary>
public sealed class SplunkOptions
{
    public const string SectionName = "Splunk";

    /// <summary>HEC base address, e.g. <c>https://127.0.0.1:8088</c>. https only.</summary>
    public string? Url { get; set; }

    /// <summary>The HEC token. Secret: never logged, never in a committed file.</summary>
    public string? Token { get; set; }

    public string Index { get; set; } = "txnwatch";

    public string SourceType { get; set; } = "txnwatch:log";

    /// <summary>
    /// A PEM file with the one CA this process trusts for the HEC connection (the dev CA locally); relative paths
    /// are resolved from the content root. Unset: the operating system's trust store, which is the production path.
    /// </summary>
    public string? TrustedCaFile { get; set; }

    /// <summary>Events held in memory while Splunk is slow or down. When full, the newest event is refused.</summary>
    public int QueueLimit { get; set; } = 10_000;

    public int BatchSizeLimit { get; set; } = 100;

    public TimeSpan BufferingTimeLimit { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>A batch that still fails after this long is dropped (Serilog's batching retries with backoff until then).</summary>
    public TimeSpan RetryTimeLimit { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// One HEC request (connect, TLS, send, answer) gets this long, then counts as a failed batch. Bounds how long a
    /// hung Splunk can hold the sink's loop, and the shutdown flush. At most <see cref="MaxRequestTimeout"/>.
    /// </summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The sink's own HttpClient (created inside Serilog.Sinks.Splunk) gives up after its default 100 s, so a longer
    /// RequestTimeout would only look configured. <c>Check</c> turns the sink off above this, with a reason.
    /// </summary>
    public static readonly TimeSpan MaxRequestTimeout = TimeSpan.FromSeconds(100);
}

/// <summary>What the startup check decided: the sink's settings, or why it's off. Never contains the token in text.</summary>
public sealed class SplunkSinkSettings
{
    private SplunkSinkSettings(bool isOn, string? offReason, bool isMisconfigured, SplunkOptions options, Uri? url, X509Certificate2? trustedCa)
    {
        IsOn = isOn;
        OffReason = offReason;
        IsMisconfigured = isMisconfigured;
        Options = options;
        Url = url;
        TrustedCa = trustedCa;
    }

    public bool IsOn { get; }

    public string? OffReason { get; }

    /// <summary>True when Splunk is configured (a Url is set) but something is wrong with it: worth a warning.</summary>
    public bool IsMisconfigured { get; }

    public SplunkOptions Options { get; }

    public Uri? Url { get; }

    public X509Certificate2? TrustedCa { get; }

    public static SplunkSinkSettings On(SplunkOptions options, Uri url, X509Certificate2? trustedCa) =>
        new(true, null, false, options, url, trustedCa);

    public static SplunkSinkSettings Off(SplunkOptions options, string reason, bool misconfigured) =>
        new(false, reason, misconfigured, options, null, null);

    /// <summary>
    /// Reads the section and checks it. Never throws: any problem (missing Url or Token, a non-https Url, a CA file
    /// that is missing or isn't a certificate, a value that doesn't bind) turns the Splunk sink off with a reason, and
    /// the app keeps running with console logging. Logging must never be the reason an AML monitor doesn't start.
    /// </summary>
    public static SplunkSinkSettings FromConfiguration(IConfiguration configuration, string contentRoot)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        SplunkOptions options;
        try
        {
            options = configuration.GetSection(SplunkOptions.SectionName).Get<SplunkOptions>() ?? new SplunkOptions();
        }
#pragma warning disable CA1031 // Never throws: a bad value turns the sink off instead of stopping the app.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return Off(new SplunkOptions(), $"the {SplunkOptions.SectionName} section doesn't bind ({ex.GetType().Name}: {ex.Message})", misconfigured: true);
        }

        return Check(options, contentRoot);
    }

    /// <summary>The checks behind <see cref="FromConfiguration"/>. Never throws for any option value or content root.</summary>
    public static SplunkSinkSettings Check(SplunkOptions options, string contentRoot)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.Url))
        {
            return Off(options, "no Splunk:Url configured", misconfigured: false);
        }

        if (!Uri.TryCreate(options.Url, UriKind.Absolute, out var url))
        {
            return Off(options, $"Splunk:Url '{options.Url}' is not an absolute URL", misconfigured: true);
        }

        if (url.Scheme != Uri.UriSchemeHttps)
        {
            return Off(options, $"Splunk:Url must use https (the token travels in a header); got '{url.Scheme}'", misconfigured: true);
        }

        if (string.IsNullOrWhiteSpace(options.Token))
        {
            return Off(options, "no Splunk:Token (Development: run scripts/Set-SplunkDevSecrets.ps1; elsewhere set Splunk__Token)", misconfigured: true);
        }

        if (string.IsNullOrWhiteSpace(options.Index) || string.IsNullOrWhiteSpace(options.SourceType))
        {
            return Off(options, "Splunk:Index and Splunk:SourceType must not be empty", misconfigured: true);
        }

        if (options.QueueLimit < 1 || options.BatchSizeLimit < 1
            || options.BufferingTimeLimit <= TimeSpan.Zero || options.RetryTimeLimit <= TimeSpan.Zero
            || options.RequestTimeout <= TimeSpan.Zero)
        {
            return Off(options, "Splunk:QueueLimit, BatchSizeLimit, BufferingTimeLimit, RetryTimeLimit and RequestTimeout must be positive", misconfigured: true);
        }

        if (options.RequestTimeout > SplunkOptions.MaxRequestTimeout)
        {
            return Off(options, $"Splunk:RequestTimeout must be at most {SplunkOptions.MaxRequestTimeout.TotalSeconds:0} s (the sink's HttpClient gives up then anyway); got {options.RequestTimeout}", misconfigured: true);
        }

        X509Certificate2? ca = null;
        if (!string.IsNullOrWhiteSpace(options.TrustedCaFile))
        {
            if (ResolveCaPath(options.TrustedCaFile, contentRoot, out var path) is { } problem)
            {
                return Off(options, problem, misconfigured: true);
            }

            if (!File.Exists(path))
            {
                return Off(options, $"Splunk:TrustedCaFile not found at {path} (docker compose --profile splunk up -d creates it)", misconfigured: true);
            }

            try
            {
                ca = X509CertificateLoader.LoadCertificateFromFile(path);
            }
            catch (CryptographicException ex)
            {
                return Off(options, $"Splunk:TrustedCaFile {path} is not a certificate ({ex.Message})", misconfigured: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Off(options, $"Splunk:TrustedCaFile {path} can't be read ({ex.GetType().Name}: {ex.Message})", misconfigured: true);
            }
        }

        return On(options, url, ca);
    }

    /// <summary>
    /// An absolute CA path is used as it is; a relative one is resolved from the content root, which must then be
    /// absolute itself. Returns a reason instead of throwing: <c>Path.GetFullPath(path, basePath)</c> throws when
    /// <c>basePath</c> isn't fully qualified, and when a path holds a character no path may contain.
    /// </summary>
    private static string? ResolveCaPath(string caFile, string? contentRoot, out string path)
    {
        path = caFile;
        try
        {
            if (Path.IsPathFullyQualified(caFile))
            {
                path = Path.GetFullPath(caFile);
                return null;
            }

            if (string.IsNullOrWhiteSpace(contentRoot) || !Path.IsPathFullyQualified(contentRoot))
            {
                return $"Splunk:TrustedCaFile '{caFile}' is relative, and the content root '{contentRoot}' is not an absolute path to resolve it from";
            }

            path = Path.GetFullPath(caFile, contentRoot);
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return $"Splunk:TrustedCaFile '{caFile}' is not a valid path ({ex.Message})";
        }
    }
}
