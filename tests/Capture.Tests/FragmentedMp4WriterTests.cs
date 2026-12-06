using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Capture.Output;
using Capture.Video;
using static Capture.Tests.TestNals;

namespace Capture.Tests;

/// <summary>The parts of the fragmented MP4 writer that need no Media Foundation.</summary>
public sealed class FragmentedMp4WriterTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("capture-fmp4-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void An_access_unit_is_stored_as_length_prefixed_NAL_units_without_its_parameter_sets()
    {
        byte[] delimiter = [0x09, 0xF0];
        byte[] annexB =
        [
            .. StartCode, .. delimiter, // access unit delimiter
            .. StartCode, .. Sps,
            0, 0, 1, .. Pps,            // three-byte start code
            .. StartCode, .. Idr,
        ];

        byte[] sample = FragmentedMp4Writer.ToLengthPrefixed(annexB);

        Assert.Equal([0, 0, 0, (byte)Idr.Length, .. Idr], sample);
    }

    [Fact]
    public void Encrypted_the_file_decrypts_to_the_same_bytes_as_written_plainly_its_length_in_its_header_included()
    {
        using X509Certificate2 certificate = TestCertificates.Rsa();
        using EncryptionRecipient recipient = TestCertificates.Recipient(certificate);
        string plain = Record(Path.Combine(_folder, "take.mp4"), encryptTo: null);
        string encrypted = Record(Path.Combine(_folder, "take.mp4.enc"), recipient);

        using RSA key = certificate.GetRSAPrivateKey()!;
        using FileStream input = File.OpenRead(encrypted);
        var decrypted = new MemoryStream();
        DecryptResult result = EncryptedFile.Decrypt(input, EncryptedFile.ReadHeader(input), key, decrypted);

        Assert.Equal(DecryptOutcome.Finished, result.Outcome);
        Assert.Equal(File.ReadAllBytes(plain), decrypted.ToArray());
        Assert.Equal(-1, File.ReadAllBytes(encrypted).AsSpan().IndexOf("ftyp"u8)); // nothing of the MP4 shows
    }

    /// <summary>Records 40 frames, a key frame every 15, to a file, encrypted or not, and finishes it.</summary>
    private static string Record(string path, EncryptionRecipient? encryptTo)
    {
        var video = new H264EncoderConfig(640, 360, 30, 2_000_000, 60, H264Profile.Baseline);
        FragmentedMp4Writer writer = FragmentedMp4Writer.Create(path, video, AccessUnit(Sps, Pps), audioChannels: 0, encryptTo);
        for (int i = 0; i < 40; i++)
        {
            bool key = i % 15 == 0;
            writer.WriteVideo(AccessUnit(key ? Idr : Slice), i * 333_333L, 333_333, key);
        }

        writer.Finish();
        return path;
    }
}
