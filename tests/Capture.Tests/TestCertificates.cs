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
