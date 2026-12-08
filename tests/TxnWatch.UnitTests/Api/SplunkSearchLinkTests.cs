using System.Text.RegularExpressions;
using TxnWatch.Api.Alerts;
using TxnWatch.UnitTests.Entra;

namespace TxnWatch.UnitTests.Api;

/// <summary>The link from an alert into Splunk Web, and the two facts it copies from the Splunk app (checked, not trusted).</summary>
public partial class SplunkSearchLinkTests
{
    private const string Trace = "0123456789abcdef0123456789abcdef";

    [Fact]
    public void For_AKnownTrace_BuildsTheExactUrl()
    {
        var url = SplunkSearchLink.For("http://127.0.0.1:8000", Trace);

        // q = | savedsearch "TxnWatch - follow a trace" trace_id=<trace>, escaped as one query-string value.
        Assert.Equal(
            "http://127.0.0.1:8000/en-US/app/txnwatch/search?q=%7C%20savedsearch%20%22TxnWatch%20-%20follow%20a%20trace%22%20trace_id%3D0123456789abcdef0123456789abcdef&earliest=-14d&latest=now",
            url!.AbsoluteUri);
    }

    [Fact]
    public void For_ATrailingSlashOnTheBase_IsTrimmed()
    {
        Assert.Equal(
            SplunkSearchLink.For("http://127.0.0.1:8000", Trace),
            SplunkSearchLink.For("http://127.0.0.1:8000/", Trace));
        Assert.Equal(
            SplunkSearchLink.For("http://127.0.0.1:8000", Trace),
            SplunkSearchLink.For("http://127.0.0.1:8000///", Trace));
    }

    [Fact]
    public void For_AnHttpsBase_KeepsItsScheme_AndAPath()
    {
        var url = SplunkSearchLink.For("https://splunk.example.test/splunk/", Trace);

        Assert.StartsWith("https://splunk.example.test/splunk/en-US/app/txnwatch/search?q=", url!.AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public void For_TheQuery_SearchesThe14DayRetention_InTheTxnwatchApp()
    {
        var url = SplunkSearchLink.For("http://127.0.0.1:8000", Trace)!;

        Assert.Contains("/app/txnwatch/", url.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains("earliest=-14d", url.Query, StringComparison.Ordinal);
        Assert.Contains("latest=now", url.Query, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void For_WithoutASplunkUrl_IsNull(string? baseUrl) =>
        Assert.Null(SplunkSearchLink.For(baseUrl, Trace));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789abcdef0123456789abcde")]
    [InlineData("0123456789abcdef0123456789abcdef0")]
    [InlineData("0123456789abcdef0123456789abcdeg")]
    [InlineData("0123456789abcdef0123456789abcdef\n")]
    [InlineData(" 0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef\" | delete")]
    public void For_ATraceThatIsNotThirtyTwoLowercaseHex_IsNull_SoItNeverReachesTheSearchString(string? trace) =>
        Assert.Null(SplunkSearchLink.For("http://127.0.0.1:8000", trace));

    [Fact]
    public void Retention_EqualsTheIndexsFrozenTimePeriod()
    {
        var conf = EntraManifest.ReadRepoFile("docker", "splunk", "apps", "txnwatch", "default", "indexes.conf");
        var stanza = TxnwatchStanza().Match(conf);
        Assert.True(stanza.Success, "No [txnwatch] stanza in indexes.conf.");

        var frozen = FrozenTime().Match(stanza.Groups["body"].Value);
        Assert.True(frozen.Success, "No frozenTimePeriodInSecs in the [txnwatch] stanza.");

        Assert.Equal(SplunkSearchLink.Retention, TimeSpan.FromSeconds(long.Parse(frozen.Groups["seconds"].Value, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void TheSavedSearch_IsAStanzaOfTheSplunkApp()
    {
        var conf = EntraManifest.ReadRepoFile("docker", "splunk", "apps", "txnwatch", "default", "savedsearches.conf");

        Assert.Contains($"\n[{SplunkSearchLink.SavedSearch}]", "\n" + conf.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void TheApp_IsTheDirectoryOfTheSplunkApp()
    {
        Assert.True(Directory.Exists(Path.Combine(EntraManifest.RepoRoot(), "docker", "splunk", "apps", SplunkSearchLink.App)));
    }

    /// <summary>The <c>[txnwatch]</c> stanza up to the next one (or the end).</summary>
    [GeneratedRegex(@"^\[txnwatch\]\s*$(?<body>.*?)(?=^\[|\z)", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex TxnwatchStanza();

    [GeneratedRegex(@"^\s*frozenTimePeriodInSecs\s*=\s*(?<seconds>\d+)\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex FrozenTime();
}
