using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using TxnWatch.Observability;

namespace TxnWatch.UnitTests.Observability;

public sealed class SplunkSinkSettingsTests : IDisposable
{
    private readonly string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "txnwatch-unit-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>("Splunk:" + v.Key, v.Value)))
            .Build();

    private string WriteCaFile(string name = "dev-ca.pem")
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Test CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var certificate = request.CreateSelfSigned(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, certificate.ExportCertificatePem());
        return path;
    }

    [Fact]
    public void HttpsUrlAndToken_TurnTheSinkOn()
    {
        var settings = SplunkSinkSettings.FromConfiguration(Config(("Url", "https://127.0.0.1:8088"), ("Token", "t")), directory);

        Assert.True(settings.IsOn);
        Assert.Null(settings.OffReason);
        Assert.False(settings.IsMisconfigured);
        Assert.Equal(new Uri("https://127.0.0.1:8088"), settings.Url);
        Assert.Null(settings.TrustedCa);
        Assert.Equal("txnwatch", settings.Options.Index);
        Assert.Equal("txnwatch:log", settings.Options.SourceType);
    }

    [Fact]
    public void ARelativeCaFile_IsResolvedFromTheContentRoot_AndLoaded()
    {
        WriteCaFile();

        using var settings = Disposable(SplunkSinkSettings.FromConfiguration(
            Config(("Url", "https://127.0.0.1:8088"), ("Token", "t"), ("TrustedCaFile", "dev-ca.pem")), directory));

        Assert.True(settings.Value.IsOn);
        Assert.Equal("CN=Test CA", settings.Value.TrustedCa?.Subject);
    }

    [Fact]
    public void AnAbsoluteCaFile_IsLoaded()
    {
        var path = WriteCaFile();

        using var settings = Disposable(SplunkSinkSettings.FromConfiguration(
            Config(("Url", "https://127.0.0.1:8088"), ("Token", "t"), ("TrustedCaFile", path)), directory));

        Assert.True(settings.Value.IsOn);
    }

    [Fact]
    public void ConfigurationValuesOverrideTheDefaults()
    {
        var settings = SplunkSinkSettings.FromConfiguration(Config(
            ("Url", "https://splunk.example:8088"), ("Token", "t"), ("Index", "other"), ("QueueLimit", "5"),
            ("BatchSizeLimit", "7"), ("BufferingTimeLimit", "00:00:09"), ("RetryTimeLimit", "00:30:00"),
            ("RequestTimeout", "00:00:03")), directory);

        Assert.True(settings.IsOn);
        Assert.Equal("other", settings.Options.Index);
        Assert.Equal(5, settings.Options.QueueLimit);
        Assert.Equal(7, settings.Options.BatchSizeLimit);
        Assert.Equal(TimeSpan.FromSeconds(9), settings.Options.BufferingTimeLimit);
        Assert.Equal(TimeSpan.FromMinutes(30), settings.Options.RetryTimeLimit);
        Assert.Equal(TimeSpan.FromSeconds(3), settings.Options.RequestTimeout);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NoUrl_IsOffWithAReason_AndIsNotMisconfigured(string? url)
    {
        var settings = SplunkSinkSettings.FromConfiguration(Config(("Url", url), ("Token", "t")), directory);

        Assert.False(settings.IsOn);
        Assert.False(settings.IsMisconfigured);
        Assert.Contains("no Splunk:Url", settings.OffReason, StringComparison.Ordinal);
    }

    [Fact]
    public void NoSplunkSectionAtAll_IsOffAndNotMisconfigured()
    {
        var settings = SplunkSinkSettings.FromConfiguration(new ConfigurationBuilder().Build(), directory);

        Assert.False(settings.IsOn);
        Assert.False(settings.IsMisconfigured);
    }

    [Theory]
    [InlineData("/relative/path")]
    [InlineData("splunk:8088")]
    [InlineData("garbage ::: not a url")]
    public void AnUrlThatIsNotAbsolute_IsOffAndMisconfigured(string url)
    {
        var settings = SplunkSinkSettings.FromConfiguration(Config(("Url", url), ("Token", "t")), directory);

        Assert.False(settings.IsOn);
        Assert.True(settings.IsMisconfigured);
        Assert.NotNull(settings.OffReason);
    }

    [Fact]
    public void HttpUrl_IsRefused_BecauseTheTokenTravelsInAHeader()
    {
        var settings = SplunkSinkSettings.FromConfiguration(Config(("Url", "http://127.0.0.1:8088"), ("Token", "t")), directory);

        Assert.False(settings.IsOn);
        Assert.True(settings.IsMisconfigured);
        Assert.Contains("https", settings.OffReason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void MissingToken_IsOff_AndTheReasonSaysHowToSetIt(string? token)
    {
        var settings = SplunkSinkSettings.FromConfiguration(Config(("Url", "https://127.0.0.1:8088"), ("Token", token)), directory);

        Assert.False(settings.IsOn);
        Assert.True(settings.IsMisconfigured);
        Assert.Contains("Set-SplunkDevSecrets.ps1", settings.OffReason, StringComparison.Ordinal);
        Assert.Contains("Splunk__Token", settings.OffReason, StringComparison.Ordinal);
    }

    [Fact]
    public void TheOffReason_NeverContainsTheToken()
    {
        var settings = SplunkSinkSettings.FromConfiguration(
            Config(("Url", "http://127.0.0.1:8088"), ("Token", "super-secret-token-value")), directory);

        Assert.DoesNotContain("super-secret-token-value", settings.OffReason, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingCaFile_IsOffAndMisconfigured()
    {
        var settings = SplunkSinkSettings.FromConfiguration(
            Config(("Url", "https://127.0.0.1:8088"), ("Token", "t"), ("TrustedCaFile", "nope.pem")), directory);

        Assert.False(settings.IsOn);
        Assert.True(settings.IsMisconfigured);
        Assert.Contains("not found", settings.OffReason, StringComparison.Ordinal);
    }

    [Fact]
    public void GarbageCaFile_IsOffAndMisconfigured()
    {
        File.WriteAllText(Path.Combine(directory, "garbage.pem"), "this is not a certificate");

        var settings = SplunkSinkSettings.FromConfiguration(
            Config(("Url", "https://127.0.0.1:8088"), ("Token", "t"), ("TrustedCaFile", "garbage.pem")), directory);

        Assert.False(settings.IsOn);
        Assert.True(settings.IsMisconfigured);
        Assert.Contains("is not a certificate", settings.OffReason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Index", "")]
    [InlineData("Index", "  ")]
    [InlineData("SourceType", "")]
    public void EmptyIndexOrSourceType_IsOffAndMisconfigured(string key, string value)
    {
        var settings = SplunkSinkSettings.FromConfiguration(
            Config(("Url", "https://127.0.0.1:8088"), ("Token", "t"), (key, value)), directory);

        Assert.False(settings.IsOn);
        Assert.True(settings.IsMisconfigured);
    }

    [Theory]
    [InlineData("QueueLimit", "0")]
    [InlineData("QueueLimit", "-1")]
    [InlineData("BatchSizeLimit", "0")]
    [InlineData("BufferingTimeLimit", "00:00:00")]
    [InlineData("BufferingTimeLimit", "-00:00:01")]
    [InlineData("RetryTimeLimit", "00:00:00")]
    [InlineData("RequestTimeout", "00:00:00")]
    [InlineData("RequestTimeout", "-00:00:05")]
    public void NonPositiveLimits_AreOffAndMisconfigured(string key, string value)
    {
        var settings = SplunkSinkSettings.FromConfiguration(
            Config(("Url", "https://127.0.0.1:8088"), ("Token", "t"), (key, value)), directory);

        Assert.False(settings.IsOn);
        Assert.True(settings.IsMisconfigured);
        Assert.Contains("positive", settings.OffReason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("00:01:40", true)]
    [InlineData("00:01:41", false)]
    [InlineData("1.00:00:00", false)]
    public void RequestTimeout_IsAtMost100Seconds_TheSinksOwnHttpClientTimeout(string value, bool on)
    {
        var settings = SplunkSinkSettings.FromConfiguration(
            Config(("Url", "https://127.0.0.1:8088"), ("Token", "t"), ("RequestTimeout", value)), directory);

        Assert.Equal(on, settings.IsOn);
        if (!on)
        {
            Assert.True(settings.IsMisconfigured);
            Assert.Contains("at most 100 s", settings.OffReason, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("BufferingTimeLimit", "banana")]
    [InlineData("RetryTimeLimit", "ten minutes")]
    [InlineData("QueueLimit", "lots")]
    public void AValueThatDoesNotBind_TurnsTheSinkOff_AndNeverThrows(string key, string value)
    {
        var settings = SplunkSinkSettings.FromConfiguration(
            Config(("Url", "https://127.0.0.1:8088"), ("Token", "t"), (key, value)), directory);

        Assert.False(settings.IsOn);
        Assert.True(settings.IsMisconfigured);
        Assert.Contains("doesn't bind", settings.OffReason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("relative/content-root")]
    [InlineData("")]
    [InlineData(null)]
    public void AnAbsoluteCaFile_IsLoaded_WhateverTheContentRoot(string? contentRoot)
    {
        // Path.GetFullPath(path, basePath) throws for a base path that isn't fully qualified, even when path is absolute.
        var path = WriteCaFile();

        using var settings = Disposable(SplunkSinkSettings.Check(
            new SplunkOptions { Url = "https://127.0.0.1:8088", Token = "t", TrustedCaFile = path }, contentRoot!));

        Assert.True(settings.Value.IsOn, settings.Value.OffReason);
        Assert.Equal("CN=Test CA", settings.Value.TrustedCa?.Subject);
    }

    [Theory]
    [InlineData("relative/content-root")]
    [InlineData("")]
    [InlineData(null)]
    public void ARelativeCaFile_WithoutAnAbsoluteContentRoot_IsOff_NotAnException(string? contentRoot)
    {
        var settings = SplunkSinkSettings.Check(
            new SplunkOptions { Url = "https://127.0.0.1:8088", Token = "t", TrustedCaFile = "dev-ca.pem" }, contentRoot!);

        Assert.False(settings.IsOn);
        Assert.True(settings.IsMisconfigured);
        Assert.Contains("content root", settings.OffReason, StringComparison.Ordinal);
    }

    [Fact]
    public void ACaPathNoFileSystemAccepts_IsOff_NotAnException()
    {
        var settings = SplunkSinkSettings.Check(
            new SplunkOptions { Url = "https://127.0.0.1:8088", Token = "t", TrustedCaFile = "dev\0ca.pem" }, directory);

        Assert.False(settings.IsOn);
        Assert.True(settings.IsMisconfigured);
        Assert.Contains("not a valid path", settings.OffReason, StringComparison.Ordinal);
    }

    [Fact]
    public void Check_OnTheOptionsObject_BehavesLikeFromConfiguration()
    {
        var on = SplunkSinkSettings.Check(new SplunkOptions { Url = "https://127.0.0.1:8088", Token = "t" }, directory);
        var off = SplunkSinkSettings.Check(new SplunkOptions { Url = "https://127.0.0.1:8088" }, directory);

        Assert.True(on.IsOn);
        Assert.False(off.IsOn);
    }

    // The settings own the CA certificate; the tests dispose it so no handle keeps the temp file open.
    private static DisposableSettings Disposable(SplunkSinkSettings settings) => new(settings);

    private sealed class DisposableSettings(SplunkSinkSettings value) : IDisposable
    {
        public SplunkSinkSettings Value { get; } = value;

        public void Dispose() => Value.TrustedCa?.Dispose();
    }
}
