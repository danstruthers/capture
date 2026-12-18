using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AppLog = Capture.Log;

namespace Capture.Output;

/// <summary>
/// Whether the SIP server that answers over TLS is the one the account names: its certificate has
/// to be for that name or address, in date, and issued by an authority that is trusted. Those are
/// the ones Windows trusts; or, with a file of certificates (--sip-ca), for a server with an
/// authority of its own, the ones in it and no others. A server that fails is sent nothing, not
/// even a registration.
/// </summary>
internal sealed class SipServerTrust : IDisposable
{
    /// <summary>What a certificate has to be good for: being a TLS server.</summary>
    private static readonly Oid ServerAuthentication = new("1.3.6.1.5.5.7.3.1");

    private readonly SipAccount _account;
    private readonly X509Certificate2Collection? _authorities;
    private string? _problem;

    /// <param name="account">The account, with the server's name and the file of its authorities, if it has one. Throws <see cref="ArgumentException"/> if that cannot be used.</param>
    public SipServerTrust(SipAccount account)
    {
        _account = account;
        _authorities = account.AuthorityFile is { } file ? LoadAuthorities(file) : null;
    }

    /// <summary>What was wrong with the certificate the server last gave; null if nothing was, or none has come yet.</summary>
    public string? Problem => Volatile.Read(ref _problem);

    /// <summary>For the TLS connection: whether to go on with the server that gave this certificate. Says why not in the log, once for each reason. Threads: any.</summary>
    public bool Accept(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors windows)
    {
        string? problem = Check(certificate as X509Certificate2, chain, windows);
        string? before = Interlocked.Exchange(ref _problem, problem);
        if (problem is not null && problem != before)
        {
            AppLog.Warn($"The SIP server at {_account.Server} was refused, and sent nothing: {problem}. It is tried again.");
        }

        return problem is null;
    }

    /// <summary>What is wrong with the server's certificate; null if nothing is.</summary>
    /// <param name="chain">The chain Windows built for it, which holds the certificates in between that the server sent.</param>
    /// <param name="windows">What Windows found: whether the name matches, and whether it trusts the certificate.</param>
    internal string? Check(X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors windows)
    {
        if (certificate is null || windows.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
        {
            return "it gave no certificate";
        }

        if (windows.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
        {
            return $"its certificate is for {Names(certificate)}, not {_account.Host}";
        }

        if (DateProblem(certificate) is { } date)
        {
            return $"its certificate {date}";
        }

        if (_authorities is not null)
        {
            return IssuedByOneOf(_authorities, certificate, chain)
                ? null
                : $"its certificate, issued by {Issuer(certificate)}, does not come from an authority in {_account.AuthorityFile} (--sip-ca)";
        }

        return windows == SslPolicyErrors.None
            ? null
            : $"its certificate, issued by {Issuer(certificate)}, is not one Windows trusts. If the server has an authority of its own, name a file with that authority's certificate (--sip-ca)";
    }

    /// <summary>
    /// The certificates in a --sip-ca file: one or more as PEM text, or one as DER (.crt and .cer
    /// files have either). Throws <see cref="ArgumentException"/>, for the person who started the
    /// capture client, if there are none or they cannot be read.
    /// </summary>
    internal static X509Certificate2Collection LoadAuthorities(string path)
    {
        if (!File.Exists(path))
        {
            throw new ArgumentException($"--sip-ca: {path} does not exist.");
        }

        var authorities = new X509Certificate2Collection();
        try
        {
            authorities.ImportFromPemFile(path);
            if (authorities.Count == 0)
            {
                authorities.Add(X509CertificateLoader.LoadCertificateFromFile(path));
            }

            return authorities;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ArgumentException($"--sip-ca: {path} cannot be read: {ex.Message}", ex);
        }
        catch (CryptographicException ex)
        {
            throw new ArgumentException($"--sip-ca: {path} has no certificate that can be read. It has to be the certificate of the authority that issued the SIP server's, as a .crt, .cer or .pem file.", ex);
        }
    }

    public void Dispose()
    {
        foreach (X509Certificate2 authority in _authorities ?? [])
        {
            authority.Dispose();
        }
    }

    /// <summary>Whether a certificate was issued by one of these authorities, if need be through certificates in between that the server sent.</summary>
    private static bool IssuedByOneOf(X509Certificate2Collection authorities, X509Certificate2 certificate, X509Chain? sent)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(authorities);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; // a private authority seldom says where to ask
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ApplicationPolicy.Add(ServerAuthentication);
        if (sent is not null)
        {
            chain.ChainPolicy.ExtraStore.AddRange(sent.ChainPolicy.ExtraStore);
            foreach (X509ChainElement element in sent.ChainElements)
            {
                chain.ChainPolicy.ExtraStore.Add(element.Certificate);
            }
        }

        return chain.Build(certificate);
    }

    private static string? DateProblem(X509Certificate2 certificate)
    {
        DateTime now = DateTime.Now;
        return now > certificate.NotAfter ? $"expired on {certificate.NotAfter:yyyy-MM-dd}"
            : now < certificate.NotBefore ? $"is valid only from {certificate.NotBefore:yyyy-MM-dd HH:mm}"
            : null;
    }

    private static string Issuer(X509Certificate2 certificate) => certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: true);

    /// <summary>The names and addresses a certificate is for, or else its subject.</summary>
    private static string Names(X509Certificate2 certificate)
    {
        string[] names = [.. certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>()
            .SelectMany(extension => extension.EnumerateDnsNames().Concat(extension.EnumerateIPAddresses().Select(address => address.ToString())))];
        return names.Length > 0 ? string.Join(", ", names) : certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
    }
}
