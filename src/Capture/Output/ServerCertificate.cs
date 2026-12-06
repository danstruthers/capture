using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Capture.Output;

/// <summary>
/// The certificate the server serves HTTPS and WSS with: from a .pfx file (--cert, with
/// --cert-password or <see cref="Options.CertificatePasswordVariable"/>), or from the Windows
/// certificate store by its thumbprint (--cert-thumbprint). Either way it needs its private key.
/// Opened at startup; a certificate that cannot be used throws <see cref="ArgumentException"/>,
/// with a message for the person who started the capture client.
/// </summary>
internal static class ServerCertificate
{
    /// <summary>The certificate the options name; null when they name none.</summary>
    public static X509Certificate2? Load(Options options)
    {
        if (options.CertificateFile is { } file)
        {
            return FromFile(file, options.CertificatePassword ?? Environment.GetEnvironmentVariable(Options.CertificatePasswordVariable));
        }

        return options.CertificateThumbprint is { } thumbprint ? FromStore(thumbprint) : null;
    }

    /// <summary>A certificate and its private key from a .pfx (PKCS #12) file.</summary>
    internal static X509Certificate2 FromFile(string path, string? password) => Usable(OpenPfx(path, password), $"--cert: the certificate in {path}");

    /// <summary>
    /// The certificate in a .pfx (PKCS #12) file (--cert), with its private key if the file has
    /// one; throws <see cref="ArgumentException"/>, saying why, if the file cannot be opened. Also
    /// what capture --decrypt takes its key from.
    /// </summary>
    internal static X509Certificate2 OpenPfx(string path, string? password)
    {
        if (!File.Exists(path))
        {
            throw new ArgumentException($"--cert: {path} does not exist.");
        }

        try
        {
            return X509CertificateLoader.LoadPkcs12FromFile(path, password);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ArgumentException($"--cert: {path} cannot be read: {ex.Message}", ex);
        }
        catch (CryptographicException ex)
        {
            throw new ArgumentException(
                $"--cert: {path} cannot be opened ({ex.Message.TrimEnd('.', ' ', '\r', '\n')}). It has to be a .pfx file; is the password right (--cert-password, or the {Options.CertificatePasswordVariable} environment variable)?",
                ex);
        }
    }

    /// <summary>A certificate from the "My" store of the current user, or else of the computer, by its SHA-1 thumbprint.</summary>
    internal static X509Certificate2 FromStore(string thumbprint)
    {
        foreach (StoreLocation location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            using var store = new X509Store(StoreName.My, location);
            try
            {
                store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            }
            catch (CryptographicException)
            {
                continue; // no such store, or not readable by this account
            }

            X509Certificate2Collection all = store.Certificates;
            X509Certificate2Collection found = all.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
            X509Certificate2? certificate = found.Count > 0 ? found[0] : null;
            foreach (X509Certificate2 other in all.Concat(found).Where(other => !ReferenceEquals(other, certificate)))
            {
                other.Dispose();
            }

            if (certificate is not null)
            {
                return Usable(certificate, $"--cert-thumbprint: the certificate {thumbprint} in the {location} \"My\" store");
            }
        }

        throw new ArgumentException(
            $"--cert-thumbprint: no certificate with the thumbprint {thumbprint} is in the \"My\" store of this user or of this computer. certmgr.msc and certlm.msc show them (Personal, Certificates).");
    }

    /// <summary>The certificate, if this account can use its private key; otherwise throws, saying why.</summary>
    private static X509Certificate2 Usable(X509Certificate2 certificate, string what)
    {
        string? problem;
        try
        {
            using AsymmetricAlgorithm? key = (AsymmetricAlgorithm?)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey();
            problem = !certificate.HasPrivateKey ? "has no private key, which serving HTTPS needs: export it with its private key, as a .pfx"
                : key is null ? "has a private key of a kind that cannot serve HTTPS (RSA or ECDSA is needed)"
                : null;
        }
        catch (CryptographicException ex)
        {
            problem = $"has a private key this account cannot use ({ex.Message.TrimEnd('.', ' ', '\r', '\n')})";
        }

        if (problem is not null)
        {
            certificate.Dispose();
            throw new ArgumentException($"{what} {problem}.");
        }

        return certificate;
    }

    /// <summary>A warning about a certificate that browsers will refuse because of its dates; null when they are fine.</summary>
    internal static string? DateWarning(X509Certificate2 certificate, DateTime now)
    {
        if (now > certificate.NotAfter)
        {
            return $"The server's certificate ({certificate.Subject}) expired on {certificate.NotAfter:yyyy-MM-dd}: browsers will refuse the connection.";
        }

        return now < certificate.NotBefore
            ? $"The server's certificate ({certificate.Subject}) is valid only from {certificate.NotBefore:yyyy-MM-dd HH:mm}: until then browsers will refuse the connection."
            : null;
    }
}
