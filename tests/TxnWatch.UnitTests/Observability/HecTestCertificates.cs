using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TxnWatch.UnitTests.Observability;

/// <summary>
/// A throwaway CA (written to a PEM file, as Splunk:TrustedCaFile expects) and two server certificates it issued: one
/// for 127.0.0.1, where the test endpoints listen, and one for another host only.
/// </summary>
public sealed class HecTestCertificates : IDisposable
{
    private readonly string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "txnwatch-unit-" + Guid.NewGuid().ToString("N"))).FullName;

    public HecTestCertificates()
    {
        var notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        var notAfter = DateTimeOffset.UtcNow.AddDays(1);

        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=TxnWatch unit test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        Ca = caRequest.CreateSelfSigned(notBefore, notAfter);
        CaFile = Path.Combine(directory, "ca.pem");
        File.WriteAllText(CaFile, Ca.ExportCertificatePem());

        var forLoopback = new SubjectAlternativeNameBuilder();
        forLoopback.AddIpAddress(IPAddress.Loopback);
        Server = Issue("CN=127.0.0.1", forLoopback, [1, 2, 3, 4], notBefore, notAfter);

        var forAnotherHost = new SubjectAlternativeNameBuilder();
        forAnotherHost.AddDnsName("splunk.invalid");
        WrongHostServer = Issue("CN=splunk.invalid", forAnotherHost, [5, 6, 7, 8], notBefore, notAfter);
    }

    /// <summary>The CA. Only its certificate goes to <see cref="CaFile"/>; its key signs the two below and nothing else.</summary>
    public X509Certificate2 Ca { get; }

    public string CaFile { get; }

    /// <summary>Issued by <see cref="Ca"/> for IP 127.0.0.1.</summary>
    public X509Certificate2 Server { get; }

    /// <summary>Issued by the same <see cref="Ca"/>, for DNS splunk.invalid only: trusted, but not for 127.0.0.1.</summary>
    public X509Certificate2 WrongHostServer { get; }

    public void Dispose()
    {
        Server.Dispose();
        WrongHostServer.Dispose();
        Ca.Dispose();
        Directory.Delete(directory, recursive: true);
    }

    private X509Certificate2 Issue(string subject, SubjectAlternativeNameBuilder san, byte[] serial, DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var issued = request.Create(Ca, notBefore, notAfter, serial);
        using var withKey = issued.CopyWithPrivateKey(key);

        // Windows' TLS stack can't use an ephemeral key for a server: round-trip through PKCS#12.
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), password: null);
    }
}
