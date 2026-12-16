using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Capture.Output;

/// <summary>
/// The certificate the recordings are encrypted to (--encrypt-to): only its public key, which is
/// all this PC needs, so that only whoever holds the private key can decrypt them
/// (<see cref="EncryptedFile"/>). From a .cer file, or from the Windows certificate store by its
/// thumbprint. Opened at startup; one that cannot be used throws <see cref="ArgumentException"/>,
/// with a message for the person who started the capture client. Threads: any.
/// </summary>
internal sealed class EncryptionRecipient : IDisposable
{
    /// <summary>The smallest RSA key recordings are encrypted to.</summary>
    public const int MinKeyBits = 2048;

    private readonly RSA _key;
    private readonly object _lock = new();

    private EncryptionRecipient(RSA key, X509Certificate2 certificate)
    {
        _key = key;
        Thumbprint = certificate.GetCertHash(HashAlgorithmName.SHA256);
        Sha1Thumbprint = certificate.Thumbprint;
        Subject = certificate.Subject;
        NotAfter = certificate.NotAfter;
        HasPrivateKey = certificate.HasPrivateKey;
    }

    /// <summary>The SHA-256 thumbprint of the certificate, which each encrypted file's header names.</summary>
    public byte[] Thumbprint { get; }

    /// <summary>The SHA-1 thumbprint, in upper-case hex, as certmgr.msc shows it.</summary>
    public string Sha1Thumbprint { get; }

    /// <summary>Who the certificate was made for: "CN=Recordings".</summary>
    public string Subject { get; }

    /// <summary>When the certificate expires, local time.</summary>
    public DateTime NotAfter { get; }

    /// <summary>Whether this PC has the private key too (the certificate came from a store that has it), so that it could decrypt its own recordings.</summary>
    public bool HasPrivateKey { get; }

    /// <summary>The certificate as the log names it: its subject and thumbprint.</summary>
    public string Description => $"{Subject} (thumbprint {Sha1Thumbprint})";

    /// <summary>The certificate the options name (--encrypt-to); null when they name none.</summary>
    /// <param name="findInStores">Finds a certificate by its SHA-1 thumbprint: <see cref="CertificateStores.FindForEncryption"/>, unless a test says otherwise.</param>
    public static EncryptionRecipient? Load(Options options, Func<string, X509Certificate2?>? findInStores = null)
    {
        if (options.EncryptToFile is { } file)
        {
            return FromFile(file);
        }

        return options.EncryptToThumbprint is { } thumbprint ? FromStore(thumbprint, findInStores ?? CertificateStores.FindForEncryption) : null;
    }

    /// <summary>The certificate in a .cer file (DER or PEM).</summary>
    internal static EncryptionRecipient FromFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new ArgumentException($"--encrypt-to: {path} does not exist.");
        }

        X509Certificate2 certificate;
        try
        {
            certificate = X509CertificateLoader.LoadCertificateFromFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ArgumentException($"--encrypt-to: {path} cannot be read: {ex.Message}", ex);
        }
        catch (CryptographicException ex)
        {
            throw new ArgumentException(
                $"--encrypt-to: {path} cannot be opened as a certificate ({ex.Message.TrimEnd('.', ' ', '\r', '\n')}). It has to be the certificate alone, without its private key: a .cer file, as Export-Certificate makes.",
                ex);
        }

        using (certificate)
        {
            return FromCertificate(certificate, $"--encrypt-to: the certificate in {path}");
        }
    }

    /// <summary>A certificate from the Windows certificate store, by its SHA-1 thumbprint.</summary>
    /// <param name="find">Finds it, or returns null; the certificate it returns is disposed of here.</param>
    internal static EncryptionRecipient FromStore(string thumbprint, Func<string, X509Certificate2?> find)
    {
        using X509Certificate2 certificate = find(thumbprint) ?? throw new ArgumentException(
            $"--encrypt-to: no certificate with the thumbprint {thumbprint} is in the \"My\" or \"Trusted People\" store of this user or of this computer. certmgr.msc and certlm.msc show them; or give the .cer file instead.");
        return FromCertificate(certificate, $"--encrypt-to: the certificate {thumbprint}");
    }

    /// <summary>The certificate's public key, if it is RSA of <see cref="MinKeyBits"/> bits or more; otherwise throws, saying why.</summary>
    /// <param name="what">The certificate, as messages name it.</param>
    internal static EncryptionRecipient FromCertificate(X509Certificate2 certificate, string what)
    {
        RSA key = certificate.GetRSAPublicKey()
            ?? throw new ArgumentException($"{what} has a key of another kind ({certificate.PublicKey.Oid.FriendlyName ?? certificate.PublicKey.Oid.Value}): recordings can only be encrypted to an RSA key of {MinKeyBits} bits or more.");
        if (key.KeySize < MinKeyBits)
        {
            int bits = key.KeySize;
            key.Dispose();
            throw new ArgumentException($"{what} has an RSA key of {bits} bits: recordings can only be encrypted to one of {MinKeyBits} bits or more.");
        }

        return new EncryptionRecipient(key, certificate);
    }

    /// <summary>Encrypts a content key to the certificate's RSA key, with OAEP and SHA-256.</summary>
    public byte[] WrapKey(ReadOnlySpan<byte> contentKey)
    {
        lock (_lock)
        {
            return _key.Encrypt(contentKey.ToArray(), RSAEncryptionPadding.OaepSHA256);
        }
    }

    /// <summary>A warning about a certificate that has expired by <paramref name="now"/>; null when it has not.</summary>
    public string? DateWarning(DateTime now) =>
        now > NotAfter
            ? $"The certificate the recordings are encrypted to ({Subject}) expired on {NotAfter:yyyy-MM-dd}. They are still encrypted to it, and its private key still decrypts them; replace it when you can."
            : null;

    /// <summary>Lets go of the public key.</summary>
    public void Dispose() => _key.Dispose();
}

/// <summary>Looks certificates up in the Windows certificate stores, only reading them.</summary>
internal static class CertificateStores
{
    /// <summary>Where a certificate to encrypt to is looked for: "My", then "Trusted People", of the current user, then of the computer.</summary>
    private static readonly (StoreName Name, StoreLocation Location)[] ForEncryption =
    [
        (StoreName.My, StoreLocation.CurrentUser),
        (StoreName.My, StoreLocation.LocalMachine),
        (StoreName.TrustedPeople, StoreLocation.CurrentUser),
        (StoreName.TrustedPeople, StoreLocation.LocalMachine),
    ];

    /// <summary>Where a certificate with its private key is looked for: "My" of the current user, then of the computer.</summary>
    private static readonly (StoreName Name, StoreLocation Location)[] Personal =
    [
        (StoreName.My, StoreLocation.CurrentUser),
        (StoreName.My, StoreLocation.LocalMachine),
    ];

    /// <summary>A certificate to encrypt to, by its SHA-1 thumbprint; null if none of those stores has it.</summary>
    public static X509Certificate2? FindForEncryption(string thumbprint) =>
        Find(ForEncryption, certificate => certificate.Thumbprint.Equals(thumbprint, StringComparison.OrdinalIgnoreCase));

    /// <summary>A certificate in "My" by its SHA-1 thumbprint, to decrypt with: one that has its private key, if any does; null if there is none.</summary>
    public static X509Certificate2? FindPersonal(string thumbprint) =>
        Find(Personal, certificate => certificate.Thumbprint.Equals(thumbprint, StringComparison.OrdinalIgnoreCase), withPrivateKey: true);

    /// <summary>A certificate in "My" by its SHA-256 thumbprint, as an encrypted file's header names it, to decrypt with: one that has its private key, if any does; null if there is none.</summary>
    public static X509Certificate2? FindPersonalBySha256(byte[] thumbprint) =>
        Find(Personal, certificate => certificate.GetCertHash(HashAlgorithmName.SHA256).AsSpan().SequenceEqual(thumbprint), withPrivateKey: true);

    /// <summary>
    /// The first certificate that matches, in the stores in order; with <paramref name="withPrivateKey"/>,
    /// the first that also has its private key, if any does (a copy without it in one store does not
    /// hide one with it in the next), else the first that matches. The others it opened are disposed of.
    /// </summary>
    private static X509Certificate2? Find((StoreName Name, StoreLocation Location)[] stores, Func<X509Certificate2, bool> matches, bool withPrivateKey = false)
    {
        X509Certificate2? first = null;
        foreach ((StoreName name, StoreLocation location) in stores)
        {
            using var store = new X509Store(name, location);
            try
            {
                store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            }
            catch (CryptographicException)
            {
                continue; // no such store, or not readable by this account
            }

            X509Certificate2? found = null;
            foreach (X509Certificate2 certificate in store.Certificates)
            {
                if (found is null && matches(certificate) && (!withPrivateKey || certificate.HasPrivateKey))
                {
                    found = certificate;
                }
                else if (first is null && withPrivateKey && matches(certificate))
                {
                    first = certificate; // kept in case none has its private key
                }
                else
                {
                    certificate.Dispose();
                }
            }

            if (found is not null)
            {
                first?.Dispose();
                return found;
            }
        }

        return first;
    }
}
