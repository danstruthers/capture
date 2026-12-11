using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Capture.Output;

namespace Capture;

/// <summary>
/// capture --decrypt: decrypts recordings and event logs encrypted with --encrypt-to
/// (<see cref="EncryptedFile"/>), each to its name without .enc, beside it or in --output-dir. The
/// private key is that of --cert (a .pfx file) or --cert-thumbprint, or else that of the
/// certificate each file names, from "My" of the current user, then of the computer. Needs nothing
/// of the capture's machinery.
/// <para>
/// A file is decrypted into a temporary file beside where it goes, and renamed into place, so that
/// nothing is left half written. Exit codes: 0 when every file was decrypted whole;
/// <see cref="UnfinishedExitCode"/> when one was never finished (it is decrypted up to where it
/// ends); 1 when one could not be decrypted (no key for it, damaged or changed: what came before
/// the damage is decrypted all the same); 2 for a certificate that cannot be used.
/// </para>
/// </summary>
internal static class DecryptCommand
{
    /// <summary>The exit code when a file was never finished, and was decrypted up to where it ends.</summary>
    public const int UnfinishedExitCode = 4;

    private const string TemporaryExtension = ".decrypting";

    /// <summary>Decrypts the files <paramref name="options"/> name, and says how each went; returns the exit code.</summary>
    /// <param name="findBySha1">Finds a certificate in the store by its SHA-1 thumbprint (--cert-thumbprint): <see cref="CertificateStores.FindPersonal"/> unless a test says otherwise.</param>
    /// <param name="findBySha256">Finds a certificate in the store by the SHA-256 thumbprint a file names: <see cref="CertificateStores.FindPersonalBySha256"/> unless a test says otherwise.</param>
    public static int Run(Options options, TextWriter output, TextWriter error, Func<string, X509Certificate2?>? findBySha1 = null, Func<byte[], X509Certificate2?>? findBySha256 = null)
    {
        X509Certificate2? given;
        try
        {
            given = options.CertificateFile is { } file
                ? WithPrivateKey(ServerCertificate.OpenPfx(file, options.CertificatePassword ?? Environment.GetEnvironmentVariable(Options.CertificatePasswordVariable)), $"--cert: the certificate in {file}")
                : options.CertificateThumbprint is { } thumbprint
                    ? WithPrivateKey(
                        (findBySha1 ?? CertificateStores.FindPersonal)(thumbprint) ?? throw new ArgumentException(
                            $"--cert-thumbprint: no certificate with the thumbprint {thumbprint} is in the \"My\" store of this user or of this computer. certmgr.msc and certlm.msc show them (Personal, Certificates)."),
                        $"--cert-thumbprint: the certificate {thumbprint}")
                    : null;
        }
        catch (ArgumentException ex)
        {
            error.WriteLine($"capture: {ex.Message}");
            return 2;
        }

        using (given)
        {
            int exitCode = 0;
            foreach (string file in options.DecryptFiles)
            {
                int code = DecryptOne(file, options, given, findBySha256 ?? CertificateStores.FindPersonalBySha256, output, error);
                exitCode = exitCode == 1 || code == 1 ? 1 : Math.Max(exitCode, code);
            }

            return exitCode;
        }
    }

    /// <summary>The certificate, if it has an RSA private key this account can use; otherwise disposes of it and throws, saying why.</summary>
    private static X509Certificate2 WithPrivateKey(X509Certificate2 certificate, string what)
    {
        using RSA? key = PrivateKey(certificate, out string? problem);
        if (key is null)
        {
            certificate.Dispose();
            throw new ArgumentException($"{what} {problem}.");
        }

        return certificate;
    }

    /// <summary>
    /// The certificate's RSA private key, if this account can use it; otherwise null, with what is
    /// wrong (<paramref name="problem"/>, to follow the certificate's name: "has no private key, ...").
    /// </summary>
    private static RSA? PrivateKey(X509Certificate2 certificate, out string? problem)
    {
        try
        {
            RSA? key = certificate.GetRSAPrivateKey();
            problem = !certificate.HasPrivateKey ? "has no private key, which decrypting needs: export it with its private key, as a .pfx"
                : key is null ? "has a private key that is not RSA, so recordings cannot have been encrypted to it"
                : null;
            return key;
        }
        catch (CryptographicException ex)
        {
            problem = $"has a private key this account cannot use ({ex.Message.TrimEnd('.', ' ', '\r', '\n')})";
            return null;
        }
    }

    /// <summary>Decrypts one file; returns its exit code (0, 1 or <see cref="UnfinishedExitCode"/>).</summary>
    private static int DecryptOne(string file, Options options, X509Certificate2? given, Func<byte[], X509Certificate2?> findBySha256, TextWriter output, TextWriter error)
    {
        string name = Path.GetFileName(file);
        int Fail(string why)
        {
            error.WriteLine($"capture: {name} {why}");
            return 1;
        }

        if (!EncryptedFile.IsEncrypted(file))
        {
            return Fail($"is not an encrypted recording or event log: its name does not end in {EncryptedFile.Extension}.");
        }

        if (!File.Exists(file))
        {
            return Fail($"does not exist ({file}).");
        }

        string folder = options.OutputDirectoryGiven ? options.OutputDirectory : Path.GetDirectoryName(file)!;
        string target = Path.Combine(folder, Path.GetFileName(EncryptedFile.WithoutExtension(file)));
        if (File.Exists(target) && !options.Overwrite)
        {
            return Fail($"is not decrypted: {target} exists already. --overwrite replaces it.");
        }

        string temporary = target + TemporaryExtension;
        try
        {
            // Shared: the file may still be being written, or offloaded.
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20);
            EncryptedFileHeader header;
            try
            {
                header = EncryptedFile.ReadHeader(input);
            }
            catch (InvalidDataException ex)
            {
                return Fail($"cannot be decrypted: {ex.Message}.");
            }

            using X509Certificate2? found = given is null ? findBySha256(header.Recipient) : null;
            X509Certificate2? certificate = given ?? found;
            string recipient = Convert.ToHexString(header.Recipient);
            if (certificate is null)
            {
                return Fail($"is encrypted to a certificate (SHA-256 thumbprint {recipient}) that is not in the \"My\" store of this user or of this computer with its private key. Give its .pfx file with --cert.");
            }

            if (!certificate.GetCertHash(HashAlgorithmName.SHA256).AsSpan().SequenceEqual(header.Recipient))
            {
                return Fail($"is encrypted to another certificate (SHA-256 thumbprint {recipient}), not to {certificate.Subject} (thumbprint {certificate.Thumbprint}).");
            }

            using RSA? key = PrivateKey(certificate, out string? problem);
            if (key is null)
            {
                return Fail($"is encrypted to {certificate.Subject} (thumbprint {certificate.Thumbprint}), but that certificate {problem}.");
            }

            Directory.CreateDirectory(folder);
            DecryptResult result;
            using (var plain = new FileStream(temporary, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20))
            {
                try
                {
                    result = EncryptedFile.Decrypt(input, header, key, plain);
                }
                catch (InvalidDataException ex)
                {
                    plain.Dispose();
                    File.Delete(temporary);
                    return Fail($"cannot be decrypted: {ex.Message}.");
                }
            }

            if (result.Bytes == 0 && result.Outcome != DecryptOutcome.Finished)
            {
                File.Delete(temporary);
                return result.Outcome == DecryptOutcome.Damaged
                    ? Fail($"cannot be decrypted: {result.Problem}.")
                    : Unfinished(error, name, $"{result.Problem}, so there is nothing in it to decrypt");
            }

            File.Move(temporary, target, overwrite: true);
            string size = $"{result.Bytes / 1_048_576.0:0.0} MB";
            switch (result.Outcome)
            {
                case DecryptOutcome.Finished:
                    output.WriteLine($"Decrypted {name} to {target} ({size}).");
                    return 0;
                case DecryptOutcome.Unfinished:
                    return Unfinished(error, name, $"{result.Problem}. What it holds up to there is decrypted to {target} ({size}); a recording plays up to its last fragment");
                default:
                    return Fail($"is damaged or was changed: {result.Problem}. What came before is decrypted to {target} ({size}).");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception deleting) when (deleting is IOException or UnauthorizedAccessException)
            {
                // Said below; the temporary file is not worth another message.
            }

            return Fail($"could not be decrypted: {ex.Message}");
        }
    }

    private static int Unfinished(TextWriter error, string name, string what)
    {
        error.WriteLine($"capture: warning: {name} was never finished: {what}.");
        return UnfinishedExitCode;
    }
}
