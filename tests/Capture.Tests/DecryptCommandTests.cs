using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Capture.Output;

namespace Capture.Tests;

/// <summary>
/// capture --decrypt (<see cref="DecryptCommand"/>): where the key comes from, where the files go,
/// and the exit code and message of each outcome. The certificate store is never touched: its
/// lookups are stand-ins here.
/// </summary>
public sealed class DecryptCommandTests : IDisposable
{
    private const string Password = "test-password";
    private static readonly byte[] Content = RandomNumberGenerator.GetBytes(10_000);

    private readonly string _folder = Directory.CreateTempSubdirectory("capture-decrypt-").FullName;
    private readonly X509Certificate2 _certificate = TestCertificates.Rsa();
    private readonly EncryptionRecipient _recipient;
    private readonly string _pfx;
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    public DecryptCommandTests()
    {
        _recipient = TestCertificates.Recipient(_certificate);
        _pfx = TestCertificates.ExportPfx(_certificate, Path.Combine(_folder, "key.pfx"), Password);
    }

    public void Dispose()
    {
        _recipient.Dispose();
        _certificate.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void A_file_is_decrypted_beside_itself_or_into_the_output_folder_and_not_over_another_unless_told_to()
    {
        string file = Encrypted("take.mp4.enc");

        Assert.Equal(0, Run(file, "--cert", _pfx, "--cert-password", Password));
        Assert.Equal(Content, File.ReadAllBytes(Path.Combine(_folder, "take.mp4")));
        Assert.Contains("Decrypted take.mp4.enc", _output.ToString());

        File.WriteAllText(Path.Combine(_folder, "take.mp4"), "already here");
        Assert.Equal(1, Run(file, "--cert", _pfx, "--cert-password", Password));
        Assert.Contains("--overwrite", _error.ToString());
        Assert.Equal("already here", File.ReadAllText(Path.Combine(_folder, "take.mp4")));
        Assert.Equal(0, Run(file, "--cert", _pfx, "--cert-password", Password, "--overwrite"));
        Assert.Equal(Content, File.ReadAllBytes(Path.Combine(_folder, "take.mp4")));

        string elsewhere = Path.Combine(_folder, "elsewhere");
        Assert.Equal(0, Run(file, "--cert", _pfx, "--cert-password", Password, "--output-dir", elsewhere));
        Assert.Equal(Content, File.ReadAllBytes(Path.Combine(elsewhere, "take.mp4")));
        Assert.Empty(Directory.GetFiles(_folder, "*.decrypting"));
    }

    [Fact]
    public void Without_a_certificate_named_the_one_the_file_names_is_looked_up_by_its_thumbprint()
    {
        string file = Encrypted("take.mp4.enc");
        byte[]? asked = null;

        Assert.Equal(0, Run([file], findBySha256: thumbprint =>
        {
            asked = thumbprint;
            return X509CertificateLoader.LoadPkcs12FromFile(_pfx, Password);
        }));
        Assert.Equal(_recipient.Thumbprint, asked);

        Assert.Equal(1, Run([file, "--overwrite"], findBySha256: _ => null));
        Assert.Contains("is not in the \"My\" store", _error.ToString());
    }

    [Fact]
    public void A_file_never_finished_is_decrypted_up_to_where_it_ends_and_exits_with_its_own_code()
    {
        string file = Encrypted("take.mp4.enc", finished: false);

        Assert.Equal(DecryptCommand.UnfinishedExitCode, Run(file, "--cert", _pfx, "--cert-password", Password));

        Assert.Equal(Content, File.ReadAllBytes(Path.Combine(_folder, "take.mp4")));
        Assert.Contains("warning: take.mp4.enc was never finished", _error.ToString());
    }

    [Fact]
    public void A_damaged_file_fails_keeping_what_came_before_and_a_finished_one_beside_it_is_still_decrypted()
    {
        string damaged = Encrypted("take.mp4.enc", records: 3);
        byte[] bytes = File.ReadAllBytes(damaged);
        bytes[^100] ^= 0x01; // in the third record's ciphertext, before the last record
        File.WriteAllBytes(damaged, bytes);
        string good = Encrypted("take.events.json.enc");

        Assert.Equal(1, Run([damaged, good, "--cert", _pfx, "--cert-password", Password]));

        Assert.Contains("is damaged or was changed", _error.ToString());
        Assert.Equal(Content[..(Content.Length / 3 * 2)], File.ReadAllBytes(Path.Combine(_folder, "take.mp4")));
        Assert.Equal(Content, File.ReadAllBytes(Path.Combine(_folder, "take.events.json")));
    }

    [Fact]
    public void A_file_encrypted_to_another_certificate_or_not_encrypted_at_all_is_refused()
    {
        using X509Certificate2 other = TestCertificates.Rsa(subject: "CN=someone else");
        string otherPfx = TestCertificates.ExportPfx(other, Path.Combine(_folder, "other.pfx"), Password);
        string file = Encrypted("take.mp4.enc");
        string plain = Path.Combine(_folder, "notes.mp4");
        File.WriteAllBytes(plain, Content);
        string pretending = Path.Combine(_folder, "pretending.mp4.enc");
        File.WriteAllBytes(pretending, Content);

        Assert.Equal(1, Run(file, "--cert", otherPfx, "--cert-password", Password));
        Assert.Contains("is encrypted to another certificate", _error.ToString());
        Assert.Equal(1, Run(plain, "--cert", _pfx, "--cert-password", Password));
        Assert.Contains("does not end in .enc", _error.ToString());
        Assert.Equal(1, Run(pretending, "--cert", _pfx, "--cert-password", Password));
        Assert.Contains("does not start as a file this program encrypted does", _error.ToString());
        Assert.Equal(1, Run(Path.Combine(_folder, "missing.mp4.enc"), "--cert", _pfx, "--cert-password", Password));
        Assert.False(File.Exists(Path.Combine(_folder, "take.mp4")));
    }

    [Fact]
    public void A_certificate_without_its_private_key_cannot_decrypt()
    {
        string publicOnly = Path.Combine(_folder, "public.pfx");
        using (X509Certificate2 certificateOnly = X509CertificateLoader.LoadCertificate(_certificate.RawData))
        {
            File.WriteAllBytes(publicOnly, new X509Certificate2Collection(certificateOnly).Export(X509ContentType.Pkcs12, Password)!);
        }

        Assert.Equal(2, Run(Encrypted("take.mp4.enc"), "--cert", publicOnly, "--cert-password", Password));
        Assert.Contains("has no private key", _error.ToString());
        Assert.Equal(2, Run(Encrypted("take.mp4.enc"), "--cert-thumbprint", _certificate.Thumbprint));
        Assert.Contains("no certificate with the thumbprint", _error.ToString());

        // One the file names, found in the store without its private key, is refused the same way.
        Assert.Equal(1, Run([Encrypted("take.mp4.enc"), "--overwrite"], findBySha256: _ => X509CertificateLoader.LoadCertificate(_certificate.RawData)));
        Assert.Contains($"is encrypted to {_certificate.Subject} (thumbprint {_certificate.Thumbprint}), but that certificate has no private key, which decrypting needs", _error.ToString());
    }

    /// <summary>
    /// <see cref="Content"/> encrypted to the test certificate, in <paramref name="records"/> data
    /// records, then the last one (unless <paramref name="finished"/> is false).
    /// </summary>
    private string Encrypted(string name, bool finished = true, int records = 1)
    {
        string path = Path.Combine(_folder, name);
        using var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
        using var sink = new EncryptedFileSink(file, _recipient);
        foreach (byte[] part in Content.Chunk(Content.Length / records))
        {
            sink.Append(part);
        }

        if (finished)
        {
            sink.Finish();
        }

        return path;
    }

    private int Run(string file, params string[] options) => Run([file, .. options]);

    /// <summary>Runs capture --decrypt with these arguments; a certificate looked up in the store is never found, unless the test says.</summary>
    private int Run(string[] arguments, Func<byte[], X509Certificate2?>? findBySha256 = null) =>
        DecryptCommand.Run(Options.Load(["--decrypt", .. arguments]), _output, _error, findBySha1: _ => null, findBySha256: findBySha256 ?? (_ => null));
}
