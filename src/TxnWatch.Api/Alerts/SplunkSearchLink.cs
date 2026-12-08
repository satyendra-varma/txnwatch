using System.Globalization;
using System.Text.RegularExpressions;

namespace TxnWatch.Api.Alerts;

/// <summary>
/// An alert's link into Splunk Web: M3's saved search "TxnWatch - follow a trace" for the alert's TraceId, in the TxnWatch
/// app, over the index's whole retention. One click from an alert to its transaction's journey (generator → Kafka →
/// monitor → alert), and, after a close, to the review's <c>AlertClosed</c> event, which carries the same id as
/// <c>AlertTraceId</c>.
/// </summary>
public static partial class SplunkSearchLink
{
    /// <summary>The saved search in <c>docker/splunk/apps/txnwatch/default/savedsearches.conf</c>.</summary>
    public const string SavedSearch = "TxnWatch - follow a trace";

    /// <summary>The Splunk app the link opens (its search view).</summary>
    public const string App = "txnwatch";

    /// <summary>
    /// <c>index=txnwatch</c> keeps 14 days (<c>frozenTimePeriodInSecs = 1209600</c> in the app's indexes.conf): an older
    /// trace is gone, so the link searches exactly that far back. It overrides the saved search's own 24 hours.
    /// </summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(14);

    /// <summary>
    /// The link, or null when there is nothing to link to: no Splunk configured (<c>Alerts:SplunkWebUrl</c> unset) or no
    /// TraceId (alerts raised before M3). A TraceId that isn't 32 lowercase hex never reaches the search string.
    /// </summary>
    public static Uri? For(string? splunkWebUrl, string? traceId)
    {
        if (string.IsNullOrWhiteSpace(splunkWebUrl) || traceId is null || !TraceIdFormat().IsMatch(traceId))
        {
            return null;
        }

        var search = $"| savedsearch \"{SavedSearch}\" trace_id={traceId}";
        var earliest = string.Create(CultureInfo.InvariantCulture, $"-{(int)Retention.TotalDays}d");
        return new Uri($"{splunkWebUrl.TrimEnd('/')}/en-US/app/{App}/search?q={Uri.EscapeDataString(search)}&earliest={earliest}&latest=now");
    }

    // \z, not $: $ also matches before a trailing newline, which would let "<32 hex> plus a newline" into the search string.
    [GeneratedRegex(@"^[0-9a-f]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TraceIdFormat();
}
