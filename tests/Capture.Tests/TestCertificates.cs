using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Capture.Output;

namespace Capture.Tests;

/// <summary>Self-signed certificates made in memory for the encryption tests; never put in a Windows certificate store.</summary>
internal static class TestCertificates
{
    /// <summary>A certificate with an RSA key of <paramref name="bits"/>, and its private key.</summary>
    public static X509Certificate2 Rsa(int bits = 2048, string subject = "CN=capture recordings test", DateTimeOffset? notAfter = null)
    {
        using RSA key = RSA.Create(bits);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-2), notAfter ?? DateTimeOffset.Now.AddDays(30));
    }

    /// <summary>A certificate with an ECDSA key, and its private key.</summary>
    public static X509Certificate2 Ecdsa()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=capture ecdsa test", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(30));
    }

    /// <summary>The certificate without its private key, as the capture PC has it.</summary>
    public static EncryptionRecipient Recipient(X509Certificate2 certificate)
    {
        using X509Certificate2 publicOnly = X509CertificateLoader.LoadCertificate(certificate.RawData);
        return EncryptionRecipient.FromCertificate(publicOnly, "the test certificate");
    }

    /// <summary>Writes the certificate alone (no private key) as a .cer file, as Export-Certificate does.</summary>
    public static string ExportCer(X509Certificate2 certificate, string path)
    {
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Cert));
        return path;
    }

    /// <summary>Writes the certificate with its private key as a .pfx file.</summary>
    public static string ExportPfx(X509Certificate2 certificate, string path, string password)
    {
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, password));
        return path;
    }
}

/// <summary>A certificate authority of a test's own, which nothing but a test's --sip-ca file trusts: it issues servers' certificates.</summary>
internal sealed class TestAuthority : IDisposable
{
    private readonly X509Certificate2 _root;

    public TestAuthority(string name = "capture test authority")
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, false, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        _root = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-2), DateTimeOffset.Now.AddDays(30));
    }

    /// <summary>The authority's own certificate as PEM text, as a --sip-ca file has it.</summary>
    public string Pem => _root.ExportCertificatePem();

    /// <summary>The authority's own certificate as DER, which a .cer file can have too.</summary>
    public byte[] Der => _root.RawData;

    /// <summary>Writes <see cref="Pem"/> to a file.</summary>
    public string WritePem(string path)
    {
        File.WriteAllText(path, Pem);
        return path;
    }

    /// <summary>A server's certificate, with its private key, for <paramref name="name"/>: a host name or an IP address.</summary>
    public X509Certificate2 Issue(string name, DateTimeOffset? notAfter = null)
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(name, out IPAddress? address))
        {
            names.AddIpAddress(address);
        }
        else
        {
            names.AddDnsName(name);
        }

        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false)); // TLS server
        using X509Certificate2 issued = request.Create(_root.SubjectName, X509SignatureGenerator.CreateForECDsa(_root.GetECDsaPrivateKey()!), DateTimeOffset.Now.AddDays(-1), notAfter ?? DateTimeOffset.Now.AddDays(20), RandomNumberGenerator.GetBytes(8));
        using X509Certificate2 withKey = issued.CopyWithPrivateKey(key);

        // Windows' TLS cannot use a key that is only in memory: one from a .pfx has a container, deleted with the certificate.
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null);
    }

    public void Dispose() => _root.Dispose();
}
