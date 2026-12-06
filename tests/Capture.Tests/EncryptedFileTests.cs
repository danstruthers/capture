using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Capture.Output;

namespace Capture.Tests;

/// <summary>
/// The encrypted file format (<see cref="EncryptedFile"/>): what goes in comes out, a file cut short
/// decrypts as unfinished, and anything changed, moved or under another header or key does not
/// decrypt. Certificates are made in memory (<see cref="TestCertificates"/>).
/// </summary>
public sealed class EncryptedFileTests : IDisposable
{
    private static readonly byte[] First = RandomNumberGenerator.GetBytes(3000);
    private static readonly byte[] Second = RandomNumberGenerator.GetBytes(5000);
    private static readonly byte[] Third = RandomNumberGenerator.GetBytes(700);

    private readonly X509Certificate2 _certificate = TestCertificates.Rsa();
    private readonly EncryptionRecipient _recipient;
    private readonly RSA _privateKey;

    public EncryptedFileTests()
    {
        _recipient = TestCertificates.Recipient(_certificate);
        _privateKey = _certificate.GetRSAPrivateKey()!;
    }

    public void Dispose()
    {
        _privateKey.Dispose();
        _recipient.Dispose();
        _certificate.Dispose();
    }

    [Fact]
    public void Data_and_patches_come_out_as_they_went_in()
    {
        Written file = Write(patches: [(10, [1, 2, 3, 4]), (3000 + 4999, [9])]);

        (DecryptResult result, byte[] plaintext) = Decrypt(file.Bytes);

        byte[] expected = [.. First, .. Second, .. Third];
        new byte[] { 1, 2, 3, 4 }.CopyTo(expected, 10);
        expected[7999] = 9;
        Assert.Equal(new DecryptResult(DecryptOutcome.Finished, expected.Length, null), result);
        Assert.Equal(expected, plaintext);
        Assert.True(File(file.Bytes, EncryptedFile.IsComplete));
    }

    [Fact]
    public void A_whole_file_sealed_at_once_is_one_last_data_record_with_a_key_of_its_own()
    {
        byte[] json = "{ \"events\": [] }"u8.ToArray();

        byte[] once = EncryptedFile.Seal(_recipient, json);
        byte[] again = EncryptedFile.Seal(_recipient, json);

        (DecryptResult result, byte[] plaintext) = Decrypt(once);
        Assert.Equal(DecryptOutcome.Finished, result.Outcome);
        Assert.Equal(json, plaintext);
        EncryptedFileHeader header = EncryptedFile.ReadHeader(new MemoryStream(once));
        Assert.Equal(header.Bytes.Length + EncryptedFile.RecordHeaderLength + json.Length + EncryptedFile.TagLength, once.Length);
        Assert.Equal((byte)RecordKind.Data | EncryptedFile.Last, once[header.Bytes.Length + 4]);
        Assert.False(header.WrappedKey.AsSpan().SequenceEqual(EncryptedFile.ReadHeader(new MemoryStream(again)).WrappedKey), "the same key twice");
        Assert.False(header.NoncePrefix.AsSpan().SequenceEqual(EncryptedFile.ReadHeader(new MemoryStream(again)).NoncePrefix), "the same nonce prefix twice");
        Assert.Equal(_recipient.Thumbprint, header.Recipient);
    }

    [Fact]
    public void A_file_cut_short_decrypts_as_unfinished_with_every_record_that_authenticates()
    {
        Written file = Write();
        long afterSecond = file.RecordEnds[1];

        foreach ((long length, long expected) in new[]
        {
            (afterSecond, First.Length + Second.Length),             // at a record's end
            (afterSecond + 3, First.Length + Second.Length),         // part way through a record's length
            (afterSecond + 200, First.Length + Second.Length),       // part way through its ciphertext
            (file.RecordEnds[2], First.Length + Second.Length + Third.Length), // without its last record
            (file.Bytes.Length - 1, First.Length + Second.Length + Third.Length),
            (file.HeaderLength, 0),
        })
        {
            (DecryptResult result, byte[] plaintext) = Decrypt(file.Bytes[..(int)length]);

            Assert.Equal((DecryptOutcome.Unfinished, expected), (result.Outcome, result.Bytes));
            Assert.Equal(First.Concat(Second).Concat(Third).Take((int)expected), plaintext);
            Assert.False(File(file.Bytes[..(int)length], EncryptedFile.IsComplete));
        }
    }

    [Fact]
    public void A_file_whose_end_a_power_cut_left_as_zeros_decrypts_as_unfinished()
    {
        Written file = Write();
        byte[] cut = [.. file.Bytes];
        cut.AsSpan((int)file.RecordEnds[1] + 100).Clear(); // part of the third record and everything after it

        (DecryptResult result, _) = Decrypt(cut);

        Assert.Equal((DecryptOutcome.Unfinished, First.Length + Second.Length), (result.Outcome, result.Bytes));
    }

    [Fact]
    public void A_byte_changed_in_the_header_or_in_any_record_but_the_last_fails_and_nothing_after_it_is_written()
    {
        Written file = Write();
        var changes = new List<(int At, byte Mask, int Record)>();
        changes.AddRange(Enumerable.Range(0, file.HeaderLength).Select(at => (at, (byte)0x01, -1)));
        for (int record = 0; record < 3; record++)
        {
            int start = (int)(record == 0 ? file.HeaderLength : file.RecordEnds[record - 1]);
            int end = (int)file.RecordEnds[record];

            // Its length one more or less, its type, its ciphertext and its tag.
            foreach ((int at, byte mask) in new[] { (start + 3, (byte)0x01), (start + 4, (byte)0x01), (start + 4, EncryptedFile.Last), (start + 5, (byte)0x01), ((start + end) / 2, (byte)0x40), (end - 16, (byte)0x01), (end - 1, (byte)0x80) })
            {
                changes.Add((at, mask, record));
            }
        }

        foreach ((int at, byte mask, int record) in changes)
        {
            byte[] changed = [.. file.Bytes];
            changed[at] ^= mask;
            long before = new[] { First.Length, Second.Length, Third.Length }.Take(Math.Max(0, record)).Sum();

            DecryptResult result;
            try
            {
                result = Decrypt(changed).Result;
            }
            catch (InvalidDataException)
            {
                Assert.True(record == -1, $"byte {at}: only the header is refused before any record is read");
                continue;
            }

            Assert.True(result.Outcome == DecryptOutcome.Damaged && result.Bytes == before, $"byte {at} (record {record}): {result}");
        }
    }

    [Fact]
    public void A_byte_changed_in_the_last_record_loses_it_as_a_cut_would()
    {
        Written file = Write(patches: [(0, [7])]);
        byte[] changed = [.. file.Bytes];
        changed[^3] ^= 0x01;

        (DecryptResult result, byte[] plaintext) = Decrypt(changed);

        Assert.Equal((DecryptOutcome.Unfinished, First.Length + Second.Length + Third.Length), (result.Outcome, result.Bytes));
        Assert.Equal(First[0], plaintext[0]); // the patch is not applied
    }

    [Fact]
    public void Records_put_in_another_order_or_left_out_in_the_middle_fail()
    {
        Written file = Write();
        byte[] Record(int i) => file.Bytes[(int)(i == 0 ? file.HeaderLength : file.RecordEnds[i - 1])..(int)file.RecordEnds[i]];
        byte[] header = file.Bytes[..file.HeaderLength];

        Assert.Equal(DecryptOutcome.Damaged, Decrypt([.. header, .. Record(1), .. Record(0), .. Record(2), .. Record(3)]).Result.Outcome);
        Assert.Equal(DecryptOutcome.Damaged, Decrypt([.. header, .. Record(0), .. Record(2), .. Record(3)]).Result.Outcome);
        Assert.Equal(DecryptOutcome.Damaged, Decrypt([.. file.Bytes, .. Record(3)]).Result.Outcome); // more after the last
    }

    [Fact]
    public void Another_files_header_does_not_open_its_records()
    {
        Written file = Write();
        Written other = Write();

        (DecryptResult result, _) = Decrypt([.. other.Bytes[..other.HeaderLength], .. file.Bytes[file.HeaderLength..]]);

        Assert.Equal((DecryptOutcome.Damaged, 0L), (result.Outcome, result.Bytes));
        Assert.Contains("first record", result.Problem);
    }

    [Fact]
    public void Another_certificates_private_key_does_not_open_it_and_says_so()
    {
        Written file = Write();
        using X509Certificate2 other = TestCertificates.Rsa();
        using RSA otherKey = other.GetRSAPrivateKey()!;
        var input = new MemoryStream(file.Bytes);
        EncryptedFileHeader header = EncryptedFile.ReadHeader(input);

        var refusal = Assert.Throws<InvalidDataException>(() => EncryptedFile.Decrypt(input, header, otherKey, new MemoryStream()));
        Assert.Contains("cannot be opened with this private key", refusal.Message);
    }

    [Fact]
    public void What_is_not_an_encrypted_file_is_refused_at_its_header()
    {
        Assert.Contains("does not start", Assert.Throws<InvalidDataException>(() => EncryptedFile.ReadHeader(new MemoryStream("not encrypted at all, just text"u8.ToArray()))).Message);
        Assert.Contains("ends within its header", Assert.Throws<InvalidDataException>(() => EncryptedFile.ReadHeader(new MemoryStream("CAPENC"u8.ToArray()))).Message);
        Written file = Write();
        byte[] newer = [.. file.Bytes];
        newer[6] = 2;
        Assert.Contains("version 2", Assert.Throws<InvalidDataException>(() => EncryptedFile.ReadHeader(new MemoryStream(newer))).Message);
    }

    [Fact]
    public void Each_record_has_a_nonce_of_its_own_numbered_in_order_and_only_the_last_says_it_is()
    {
        Written file = Write();
        var input = new MemoryStream(file.Bytes);
        EncryptedFileHeader header = EncryptedFile.ReadHeader(input);
        using var aes = new AesGcm(_privateKey.Decrypt(header.WrappedKey, RSAEncryptionPadding.OaepSHA256), EncryptedFile.TagLength);
        byte[] headerHash = SHA256.HashData(header.Bytes);
        var nonces = new HashSet<string>();

        for (int i = 0; i < file.RecordEnds.Length; i++)
        {
            byte[] record = file.Bytes[(int)(i == 0 ? file.HeaderLength : file.RecordEnds[i - 1])..(int)file.RecordEnds[i]];
            int length = BinaryPrimitives.ReadInt32BigEndian(record);
            byte type = record[4];
            bool last = i == file.RecordEnds.Length - 1;
            Assert.Equal(last, (type & EncryptedFile.Last) != 0);

            bool Opens(uint counter, bool final)
            {
                byte[] nonce = EncryptedFile.Nonce(header.NoncePrefix, counter, final);
                try
                {
                    aes.Decrypt(nonce, record.AsSpan(5, length), record.AsSpan(5 + length), new byte[length], EncryptedFile.AssociatedData(headerHash, type, length));
                    return true;
                }
                catch (AuthenticationTagMismatchException)
                {
                    return false;
                }
            }

            Assert.True(Opens((uint)i, last), $"record {i}");
            Assert.False(Opens((uint)i, !last), $"record {i} with the other last flag");
            Assert.False(Opens((uint)i + 1, last), $"record {i} as the next one");
            Assert.True(nonces.Add(Convert.ToHexString(EncryptedFile.Nonce(header.NoncePrefix, (uint)i, last))));
        }

        Assert.NotEqual(header.NoncePrefix, EncryptedFile.ReadHeader(new MemoryStream(Write().Bytes)).NoncePrefix);
    }

    [Fact]
    public void Nothing_can_be_written_after_the_last_record()
    {
        using var writer = new EncryptedFileWriter(new MemoryStream(), _recipient);
        writer.WriteRecord(RecordKind.Data, First, last: true);

        Assert.Throws<InvalidOperationException>(() => writer.WriteRecord(RecordKind.Data, Second, last: false));
    }

    [Fact]
    public void The_encrypted_sink_splits_long_pieces_and_keeps_its_patches_for_the_last_record()
    {
        string folder = Directory.CreateTempSubdirectory("capture-encrypted-").FullName;
        try
        {
            string path = Path.Combine(folder, "take.mp4.enc");
            byte[] big = RandomNumberGenerator.GetBytes(EncryptedFile.MaxRecordLength * 2 + 10);
            using (var sink = new EncryptedFileSink(new FileStream(path, FileMode.Create, FileAccess.ReadWrite), _recipient))
            {
                sink.Append(First);
                sink.Append(big);
                Assert.Throws<ArgumentOutOfRangeException>(() => sink.Patch(First.Length + big.Length - 1, [1, 2]));
                sink.Patch(1, [0xAB]);
                Assert.False(EncryptedFile.IsComplete(path));
                sink.Finish();
            }

            Assert.True(EncryptedFile.IsComplete(path));
            (DecryptResult result, byte[] plaintext) = Decrypt(System.IO.File.ReadAllBytes(path));
            byte[] expected = [.. First, .. big];
            expected[1] = 0xAB;
            Assert.Equal(DecryptOutcome.Finished, result.Outcome);
            Assert.Equal(expected, plaintext);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Only_RSA_keys_of_2048_bits_or_more_are_encrypted_to()
    {
        using X509Certificate2 small = TestCertificates.Rsa(1024);
        using X509Certificate2 ecdsa = TestCertificates.Ecdsa();
        using X509Certificate2 large = TestCertificates.Rsa(3072);

        Assert.Contains("1024 bits", Assert.Throws<ArgumentException>(() => EncryptionRecipient.FromCertificate(small, "it")).Message);
        Assert.Contains("RSA key", Assert.Throws<ArgumentException>(() => EncryptionRecipient.FromCertificate(ecdsa, "it")).Message);
        using EncryptionRecipient recipient = EncryptionRecipient.FromCertificate(large, "it");
        Assert.Equal(large.GetCertHash(HashAlgorithmName.SHA256), recipient.Thumbprint);
    }

    [Fact]
    public void Names_with_and_without_the_extension()
    {
        Assert.True(EncryptedFile.IsEncrypted(@"C:\r\take.mp4.enc"));
        Assert.False(EncryptedFile.IsEncrypted(@"C:\r\take.mp4"));
        Assert.Equal(@"C:\r\take.mp4", EncryptedFile.WithoutExtension(@"C:\r\take.mp4.ENC"));
        Assert.Equal(@"C:\r\take.events.json.enc", RecordingJournal.PathFor(@"C:\r\take.mp4.enc"));
        Assert.Equal(@"C:\r\take.events.json", RecordingJournal.PathFor(@"C:\r\take.mp4"));
    }

    /// <summary>A file of three data records (<see cref="First"/>, <see cref="Second"/>, <see cref="Third"/>) and the patches, last.</summary>
    private Written Write(IReadOnlyList<(long, byte[])>? patches = null)
    {
        var output = new MemoryStream();
        var ends = new List<long>();
        int headerLength;
        using (var writer = new EncryptedFileWriter(output, _recipient))
        {
            headerLength = (int)output.Length;
            foreach (byte[] data in new[] { First, Second, Third })
            {
                writer.WriteRecord(RecordKind.Data, data, last: false);
                ends.Add(output.Length);
            }

            writer.WriteRecord(RecordKind.Patches, EncryptedFile.EncodePatches(patches ?? []), last: true);
            ends.Add(output.Length);
        }

        return new Written(output.ToArray(), headerLength, [.. ends]);
    }

    private (DecryptResult Result, byte[] Plaintext) Decrypt(byte[] file)
    {
        var input = new MemoryStream(file);
        var output = new MemoryStream();
        EncryptedFileHeader header = EncryptedFile.ReadHeader(input);
        DecryptResult result = EncryptedFile.Decrypt(input, header, _privateKey, output);
        return (result, output.ToArray());
    }

    /// <summary>Asks something of the bytes as a file on the disk.</summary>
    private static bool File(byte[] bytes, Func<string, bool> ask)
    {
        string path = Path.Combine(Path.GetTempPath(), $"capture-encrypted-{Guid.NewGuid():N}.enc");
        System.IO.File.WriteAllBytes(path, bytes);
        try
        {
            return ask(path);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <param name="RecordEnds">Where each record ends in <paramref name="Bytes"/>.</param>
    private sealed record Written(byte[] Bytes, int HeaderLength, long[] RecordEnds);
}
