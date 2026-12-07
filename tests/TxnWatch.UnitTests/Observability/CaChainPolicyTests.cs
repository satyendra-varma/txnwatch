using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TxnWatch.Observability;

namespace TxnWatch.UnitTests.Observability;

/// <summary>G7: with a trusted CA file the chain must end at that CA and nothing else, not even the Windows store.</summary>
public sealed class CaChainPolicyTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
    private readonly List<IDisposable> toDispose = [];

    public void Dispose()
    {
        foreach (var item in toDispose)
        {
            item.Dispose();
        }
    }

    private T Track<T>(T item)
        where T : IDisposable
    {
        toDispose.Add(item);
        return item;
    }

    private X509Certificate2 CreateCa(string name)
    {
        var key = Track(RSA.Create(2048));
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        return Track(request.CreateSelfSigned(Now.AddYears(-1), Now.AddYears(1)));
    }

    private X509Certificate2 CreateLeaf(X509Certificate2 ca, string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        var serial = new byte[8];
        RandomNumberGenerator.Fill(serial);
        serial[0] &= 0x7F;
        return Track(request.Create(ca, Now.AddDays(-1), Now.AddMonths(6), serial));
    }

    private static X509Chain ChainFor(X509Certificate2 trustedCa)
    {
        var policy = SplunkLogging.CreateChainPolicy(trustedCa);
        policy.VerificationTime = Now.UtcDateTime;
        return new X509Chain { ChainPolicy = policy };
    }

    [Fact]
    public void ALeafSignedByTheTrustedCa_BuildsAChain()
    {
        var ca = CreateCa("TxnWatch test CA");
        var leaf = CreateLeaf(ca, "splunk");
        using var chain = ChainFor(ca);

        var built = chain.Build(leaf);

        Assert.True(built, string.Join("; ", chain.ChainStatus.Select(s => s.StatusInformation)));
        Assert.Equal(ca.Thumbprint, chain.ChainElements[^1].Certificate.Thumbprint);
    }

    [Fact]
    public void ALeafSignedByAnUnrelatedCa_DoesNotBuild()
    {
        var ourCa = CreateCa("TxnWatch test CA");
        var otherCa = CreateCa("Some other CA");
        var strangerLeaf = CreateLeaf(otherCa, "splunk");
        using var chain = ChainFor(ourCa);

        var built = chain.Build(strangerLeaf);

        Assert.False(built);
        Assert.NotEmpty(chain.ChainStatus);
    }

    [Fact]
    public void TheTrustedCaItself_IsNotTrustedFromTheOperatingSystemStoreEither()
    {
        // Both CAs are only in memory, so neither is in any OS store: trust comes from the custom store alone.
        var ourCa = CreateCa("TxnWatch test CA");
        var otherCa = CreateCa("Some other CA");
        using var chainForOther = ChainFor(otherCa);

        Assert.False(chainForOther.Build(CreateLeaf(ourCa, "splunk")));
    }

    [Fact]
    public void ThePolicy_UsesCustomRootTrust_WithOnlyThatCa_AndNoRevocationCheck()
    {
        var ca = CreateCa("TxnWatch test CA");

        var policy = SplunkLogging.CreateChainPolicy(ca);

        Assert.Equal(X509ChainTrustMode.CustomRootTrust, policy.TrustMode);
        Assert.Equal(ca.Thumbprint, Assert.Single(policy.CustomTrustStore).Thumbprint);
        Assert.Equal(X509RevocationMode.NoCheck, policy.RevocationMode);
    }

    [Fact]
    public void CreateHandler_WithoutACa_KeepsTheDefaultTlsValidation()
    {
        using var handler = SplunkLogging.CreateHandler(null);

        Assert.Null(handler.SslOptions.CertificateChainPolicy);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
    }

    [Fact]
    public void CreateHandler_WithACa_PinsThePolicy_AndNeverInstallsAValidationCallback()
    {
        var ca = CreateCa("TxnWatch test CA");

        using var handler = SplunkLogging.CreateHandler(ca);

        Assert.Equal(X509ChainTrustMode.CustomRootTrust, handler.SslOptions.CertificateChainPolicy?.TrustMode);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.Equal(TimeSpan.FromSeconds(5), handler.ConnectTimeout);
    }
}
