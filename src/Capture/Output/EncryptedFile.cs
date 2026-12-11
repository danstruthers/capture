using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Capture.Output;

/// <summary>What a record of an encrypted file holds (<see cref="EncryptedFile"/>).</summary>
internal enum RecordKind : byte
{
    /// <summary>The next bytes of the plaintext.</summary>
    Data = 1,

    /// <summary>
    /// Bytes of the plaintext to replace, once it is all written: a list of (offset, bytes). Only
    /// ever the last record, which a fragmented MP4 file uses to put its length in its header.
    /// </summary>
    Patches = 2,
}

/// <summary>How decrypting a file ended (<see cref="EncryptedFile.Decrypt"/>).</summary>
internal enum DecryptOutcome
{
    /// <summary>The whole file, up to its last record, and that record's patches applied.</summary>
    Finished,

    /// <summary>
    /// The file ends without its last record: it was never finished (the program was killed, the
    /// power cut). Everything up to the last record that authenticates was written.
    /// </summary>
    Unfinished,

    /// <summary>
    /// A record part way through does not authenticate, or the file is otherwise not as it was
    /// written: changed or damaged. Everything before that record was written.
    /// </summary>
    Damaged,
}

/// <summary>What <see cref="EncryptedFile.Decrypt"/> did.</summary>
/// <param name="Bytes">The plaintext written: every record that authenticated.</param>
/// <param name="Problem">Why it is not <see cref="DecryptOutcome.Finished"/>, for people; null when it is.</param>
internal sealed record DecryptResult(DecryptOutcome Outcome, long Bytes, string? Problem);

/// <summary>The header of an encrypted file, as read (<see cref="EncryptedFile.ReadHeader"/>).</summary>
/// <param name="Recipient">The SHA-256 thumbprint of the certificate the file is encrypted to.</param>
/// <param name="WrappedKey">The content key, encrypted to that certificate's RSA key with OAEP and SHA-256.</param>
/// <param name="NoncePrefix">The first 7 bytes of every record's nonce.</param>
/// <param name="Bytes">The header as it is in the file, whose SHA-256 every record is bound to.</param>
internal sealed record EncryptedFileHeader(byte[] Recipient, byte[] WrappedKey, byte[] NoncePrefix, byte[] Bytes);

/// <summary>
/// A recording or an event log encrypted to a certificate (--encrypt-to): only whoever holds the
/// certificate's private key can decrypt it (capture --decrypt), not the PC that wrote it.
/// <para>
/// The header: the magic "CAPENC", a version byte (1), the SHA-256 thumbprint of the certificate
/// (32 bytes), the key-wrap algorithm (1: RSA-OAEP with SHA-256), the length of the wrapped key
/// (2 bytes, big-endian) and the wrapped key, a random 32-byte AES-256 content key made for this
/// file alone; then a random 7-byte nonce prefix.
/// </para>
/// <para>
/// Then the records, each: the plaintext's length (4 bytes, big-endian), the record's type (its
/// <see cref="RecordKind"/>, with <see cref="Last"/> added to the last record of the file), and the
/// plaintext encrypted with AES-256-GCM, followed by the 16-byte tag. A record's nonce is the
/// prefix, the record's number counting from 0 (4 bytes, big-endian) and 1 for the last record or
/// 0 for any other; its associated data is the SHA-256 of the header, the type byte and the length.
/// So no nonce is used twice under a key, a record cannot be moved, retyped or put under another
/// file's header, and a file cut short at a record's end is seen to lack its last record.
/// </para>
/// </summary>
internal static class EncryptedFile
{
    /// <summary>What an encrypted file's name ends in: name.mp4.enc, name.events.json.enc.</summary>
    public const string Extension = ".enc";

    /// <summary>The format's version.</summary>
    public const byte Version = 1;

    /// <summary>The key-wrap algorithm: RSA-OAEP with SHA-256.</summary>
    public const byte RsaOaepSha256 = 1;

    /// <summary>Added to a record's type on the last record of a file.</summary>
    public const byte Last = 0x80;

    /// <summary>The AES-256 content key's length.</summary>
    public const int KeyLength = 32;

    /// <summary>The length of the random part of each nonce.</summary>
    public const int NoncePrefixLength = 7;

    /// <summary>The GCM tag's length.</summary>
    public const int TagLength = 16;

    /// <summary>A record's length and type, before its ciphertext.</summary>
    public const int RecordHeaderLength = 5;

    /// <summary>The longest plaintext a record holds: longer plaintext is split. A record that says it is longer is taken as damage.</summary>
    public const int MaxRecordLength = 1 << 20;

    /// <summary>The longest wrapped key read: that of a 16384-bit RSA key.</summary>
    private const int MaxWrappedKeyLength = 2048;

    /// <summary>The first bytes of every encrypted file.</summary>
    public static ReadOnlySpan<byte> Magic => "CAPENC"u8;

    /// <summary>Whether the file's name says it is encrypted (ends in <see cref="Extension"/>).</summary>
    public static bool IsEncrypted(string path) => path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>The name without <see cref="Extension"/>: name.mp4 for name.mp4.enc; the name itself if it has none.</summary>
    public static string WithoutExtension(string path) => IsEncrypted(path) ? path[..^Extension.Length] : path;

    /// <summary>A whole file of <paramref name="plaintext"/>, encrypted to the recipient with a key of its own: data records, the last one marked so.</summary>
    public static byte[] Seal(EncryptionRecipient recipient, ReadOnlySpan<byte> plaintext)
    {
        using var buffer = new MemoryStream();
        using (var writer = new EncryptedFileWriter(buffer, recipient))
        {
            do
            {
                int length = Math.Min(plaintext.Length, MaxRecordLength);
                writer.WriteRecord(RecordKind.Data, plaintext[..length], last: length == plaintext.Length);
                plaintext = plaintext[length..];
            }
            while (!writer.Ended);
        }

        return buffer.ToArray();
    }

    /// <summary>The header of a file encrypted to the recipient with this content key and nonce prefix.</summary>
    internal static byte[] BuildHeader(EncryptionRecipient recipient, ReadOnlySpan<byte> contentKey, ReadOnlySpan<byte> noncePrefix)
    {
        byte[] wrapped = recipient.WrapKey(contentKey);
        byte[] header = new byte[Magic.Length + 1 + 32 + 1 + 2 + wrapped.Length + NoncePrefixLength];
        var at = new SpanWriter(header);
        at.Write(Magic);
        at.Write(Version);
        at.Write(recipient.Thumbprint);
        at.Write(RsaOaepSha256);
        at.WriteUInt16((ushort)wrapped.Length);
        at.Write(wrapped);
        at.Write(noncePrefix);
        return header;
    }

    /// <summary>
    /// Reads the header at the start of <paramref name="input"/>, leaving it at the first record.
    /// Throws <see cref="InvalidDataException"/>, saying why, if it is not one this program writes.
    /// </summary>
    public static EncryptedFileHeader ReadHeader(Stream input)
    {
        var bytes = new MemoryStream();
        byte[] Read(int count)
        {
            byte[] part = new byte[count];
            if (input.ReadAtLeast(part, count, throwOnEndOfStream: false) < count)
            {
                throw new InvalidDataException("it ends within its header");
            }

            bytes.Write(part);
            return part;
        }

        if (!Read(Magic.Length).AsSpan().SequenceEqual(Magic))
        {
            throw new InvalidDataException("it does not start as a file this program encrypted does");
        }

        if (Read(1)[0] is var version && version != Version)
        {
            throw new InvalidDataException($"it is of version {version} of the format, which this version of the program does not know");
        }

        byte[] recipient = Read(32);
        if (Read(1)[0] is var algorithm && algorithm != RsaOaepSha256)
        {
            throw new InvalidDataException($"its key is wrapped in a way this version of the program does not know ({algorithm})");
        }

        int wrappedLength = BinaryPrimitives.ReadUInt16BigEndian(Read(2));
        if (wrappedLength is 0 or > MaxWrappedKeyLength)
        {
            throw new InvalidDataException("its header is damaged");
        }

        byte[] wrapped = Read(wrappedLength);
        byte[] prefix = Read(NoncePrefixLength);
        return new EncryptedFileHeader(recipient, wrapped, prefix, bytes.ToArray());
    }

    /// <summary>The nonce of the record numbered <paramref name="counter"/>: the prefix, the number, and whether it is the last.</summary>
    internal static byte[] Nonce(ReadOnlySpan<byte> prefix, uint counter, bool last)
    {
        byte[] nonce = new byte[NoncePrefixLength + 5];
        prefix.CopyTo(nonce);
        BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(NoncePrefixLength), counter);
        nonce[^1] = last ? (byte)1 : (byte)0;
        return nonce;
    }

    /// <summary>A record's associated data: the SHA-256 of the file's header, the record's type and its length.</summary>
    internal static byte[] AssociatedData(ReadOnlySpan<byte> headerHash, byte type, int length)
    {
        byte[] data = new byte[headerHash.Length + RecordHeaderLength];
        headerHash.CopyTo(data);
        data[headerHash.Length] = type;
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(headerHash.Length + 1), length);
        return data;
    }

    /// <summary>A <see cref="RecordKind.Patches"/> record's plaintext: how many, then each one's offset (8 bytes), length (4) and bytes.</summary>
    internal static byte[] EncodePatches(IReadOnlyList<(long Offset, byte[] Bytes)> patches)
    {
        byte[] encoded = new byte[4 + patches.Sum(patch => 12 + patch.Bytes.Length)];
        var at = new SpanWriter(encoded);
        at.WriteUInt32((uint)patches.Count);
        foreach ((long offset, byte[] bytes) in patches)
        {
            at.WriteUInt64((ulong)offset);
            at.WriteUInt32((uint)bytes.Length);
            at.Write(bytes);
        }

        return encoded;
    }

    /// <summary>The patches a <see cref="RecordKind.Patches"/> record holds; null if it is not well formed.</summary>
    internal static List<(long Offset, byte[] Bytes)>? DecodePatches(ReadOnlySpan<byte> encoded)
    {
        if (encoded.Length < 4)
        {
            return null;
        }

        uint count = BinaryPrimitives.ReadUInt32BigEndian(encoded);
        encoded = encoded[4..];
        var patches = new List<(long, byte[])>();
        for (uint i = 0; i < count; i++)
        {
            if (encoded.Length < 12)
            {
                return null;
            }

            ulong offset = BinaryPrimitives.ReadUInt64BigEndian(encoded);
            uint length = BinaryPrimitives.ReadUInt32BigEndian(encoded[8..]);
            if (offset > long.MaxValue || length > encoded.Length - 12)
            {
                return null;
            }

            patches.Add(((long)offset, encoded.Slice(12, (int)length).ToArray()));
            encoded = encoded[(12 + (int)length)..];
        }

        return encoded.IsEmpty ? patches : null;
    }

    /// <summary>
    /// Decrypts the records after the <paramref name="header"/> (read from <paramref name="input"/>
    /// already) into <paramref name="output"/>, which has to be able to seek, for the patches. Each
    /// record is written as soon as it authenticates; see <see cref="DecryptOutcome"/> for where it
    /// stops. A record that does not authenticate is taken as the end of a file that was never
    /// finished, rather than as damage, when it is the last in the file or only zeros follow it (a
    /// power cut leaves what Windows had not yet written to the disk as zeros), and not the first.
    /// Likewise a record whose length reaches past the end of the file: it cannot be told from one
    /// cut short. (Neither gives someone who changes the file more than cutting it short would.)
    /// Throws <see cref="InvalidDataException"/> if the key does not open the header's content key.
    /// </summary>
    /// <param name="key">The private key of the certificate the header names.</param>
    public static DecryptResult Decrypt(Stream input, EncryptedFileHeader header, RSA key, Stream output)
    {
        byte[] contentKey;
        try
        {
            contentKey = key.Decrypt(header.WrappedKey, RSAEncryptionPadding.OaepSHA256);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException($"its key cannot be opened with this private key ({ex.Message.TrimEnd('.', ' ', '\r', '\n')})", ex);
        }

        if (contentKey.Length != KeyLength)
        {
            CryptographicOperations.ZeroMemory(contentKey);
            throw new InvalidDataException("its key cannot be opened with this private key");
        }

        using var aes = new AesGcm(contentKey, TagLength);
        CryptographicOperations.ZeroMemory(contentKey);
        byte[] headerHash = SHA256.HashData(header.Bytes);
        long end = input.Length;
        byte[] recordHeader = new byte[RecordHeaderLength];
        byte[] tag = new byte[TagLength];
        long written = 0;
        uint counter = 0;

        DecryptResult Unfinished(string why) => new(DecryptOutcome.Unfinished, written, why);

        // A record that does not authenticate (or cannot be one), from start to after.
        DecryptResult Failed(long start, long after) =>
            counter > 0 && (after >= end || OnlyZerosFrom(input, after, end))
                ? Unfinished($"its record {counter + 1} was not completely written")
                : new(DecryptOutcome.Damaged, written, counter == 0
                    ? "its first record does not authenticate: it was changed or damaged, or its header is another file's"
                    : $"its record {counter + 1}, at byte {start}, does not authenticate: the file was changed or damaged there");

        while (true)
        {
            long start = input.Position;
            if (start == end)
            {
                return Unfinished(counter == 0 ? "it holds no records" : $"it ends after record {counter} without its last record");
            }

            if (end - start < RecordHeaderLength)
            {
                return Unfinished($"it ends part way through record {counter + 1}");
            }

            input.ReadExactly(recordHeader);
            uint length = BinaryPrimitives.ReadUInt32BigEndian(recordHeader);
            byte type = recordHeader[4];
            bool last = (type & Last) != 0;
            var kind = (RecordKind)(type & ~Last);
            if (length > MaxRecordLength || kind is not (RecordKind.Data or RecordKind.Patches) || (kind == RecordKind.Patches && !last))
            {
                return Failed(start, start + RecordHeaderLength);
            }

            long after = start + RecordHeaderLength + length + TagLength;
            if (after > end)
            {
                return Unfinished($"it ends part way through record {counter + 1}");
            }

            byte[] ciphertext = new byte[length];
            input.ReadExactly(ciphertext);
            input.ReadExactly(tag);
            byte[] plaintext = new byte[length];
            try
            {
                aes.Decrypt(Nonce(header.NoncePrefix, counter, last), ciphertext, tag, plaintext, AssociatedData(headerHash, type, (int)length));
            }
            catch (AuthenticationTagMismatchException)
            {
                return Failed(start, after);
            }

            counter++;
            if (kind == RecordKind.Data)
            {
                output.Write(plaintext);
                written += length;
            }
            else if (!Apply(DecodePatches(plaintext), output, written))
            {
                return new(DecryptOutcome.Damaged, written, "its last record does not say what to change, as it should");
            }

            if (last)
            {
                output.Flush();
                return input.Position == end
                    ? new(DecryptOutcome.Finished, written, null)
                    : new(DecryptOutcome.Damaged, written, $"it goes on after its last record, at byte {input.Position}");
            }

            if (counter == uint.MaxValue)
            {
                return new(DecryptOutcome.Damaged, written, "it has more records than a file can");
            }
        }
    }

    /// <summary>
    /// Whether the file has its last record, judged from the records' lengths and types alone,
    /// without the key: what the offloading asks of a file it cannot read (--copy-to). It does not
    /// show that the file decrypts.
    /// </summary>
    public static bool IsComplete(string path)
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
            ReadHeader(input);
            long end = input.Length;
            byte[] recordHeader = new byte[RecordHeaderLength];
            while (end - input.Position >= RecordHeaderLength)
            {
                input.ReadExactly(recordHeader);
                long after = input.Position + BinaryPrimitives.ReadUInt32BigEndian(recordHeader) + TagLength;
                if ((recordHeader[4] & Last) != 0)
                {
                    return after == end;
                }

                input.Seek(after, SeekOrigin.Begin);
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>Applies the patches to the <paramref name="length"/> bytes written; false if they are not well formed or reach past them.</summary>
    private static bool Apply(List<(long Offset, byte[] Bytes)>? patches, Stream output, long length)
    {
        if (patches is null || patches.Any(patch => patch.Offset + patch.Bytes.Length > length))
        {
            return false;
        }

        foreach ((long offset, byte[] bytes) in patches)
        {
            output.Seek(offset, SeekOrigin.Begin);
            output.Write(bytes);
        }

        output.Seek(0, SeekOrigin.End);
        return true;
    }

    /// <summary>Whether the input from <paramref name="from"/> to <paramref name="end"/> is all zeros.</summary>
    private static bool OnlyZerosFrom(Stream input, long from, long end)
    {
        input.Seek(from, SeekOrigin.Begin);
        byte[] buffer = new byte[1 << 16];
        for (long left = end - from; left > 0;)
        {
            int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
            if (read == 0)
            {
                return true;
            }

            if (buffer.AsSpan(0, read).ContainsAnyExcept((byte)0))
            {
                return false;
            }

            left -= read;
        }

        return true;
    }

    /// <summary>Writes big-endian numbers and bytes one after another into a buffer.</summary>
    private ref struct SpanWriter(Span<byte> buffer)
    {
        private readonly Span<byte> _buffer = buffer;
        private int _at;

        public void Write(ReadOnlySpan<byte> bytes)
        {
            bytes.CopyTo(_buffer[_at..]);
            _at += bytes.Length;
        }

        public void Write(byte value) => _buffer[_at++] = value;

        public void WriteUInt16(ushort value)
        {
            BinaryPrimitives.WriteUInt16BigEndian(_buffer[_at..], value);
            _at += 2;
        }

        public void WriteUInt32(uint value)
        {
            BinaryPrimitives.WriteUInt32BigEndian(_buffer[_at..], value);
            _at += 4;
        }

        public void WriteUInt64(ulong value)
        {
            BinaryPrimitives.WriteUInt64BigEndian(_buffer[_at..], value);
            _at += 8;
        }
    }
}

/// <summary>
/// Writes an encrypted file (<see cref="EncryptedFile"/>): the header, with a new random content
/// key and nonce prefix, when it is made, then one record at a time. Each record gets the next
/// number, so that no nonce is used twice; once the last is written, nothing more can be. Not
/// thread-safe.
/// </summary>
internal sealed class EncryptedFileWriter : IDisposable
{
    private readonly Stream _output;
    private readonly AesGcm _aes;
    private readonly byte[] _noncePrefix;
    private readonly byte[] _headerHash;
    private long _counter;

    /// <summary>Writes the header to <paramref name="output"/>, which then takes the records.</summary>
    public EncryptedFileWriter(Stream output, EncryptionRecipient recipient)
    {
        byte[] contentKey = RandomNumberGenerator.GetBytes(EncryptedFile.KeyLength);
        try
        {
            _noncePrefix = RandomNumberGenerator.GetBytes(EncryptedFile.NoncePrefixLength);
            byte[] header = EncryptedFile.BuildHeader(recipient, contentKey, _noncePrefix);
            _headerHash = SHA256.HashData(header);
            _aes = new AesGcm(contentKey, EncryptedFile.TagLength);
            _output = output;
            _output.Write(header);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(contentKey);
        }
    }

    /// <summary>Whether the last record has been written.</summary>
    public bool Ended { get; private set; }

    /// <summary>Encrypts <paramref name="plaintext"/> (at most <see cref="EncryptedFile.MaxRecordLength"/>) as the next record, and writes it.</summary>
    /// <param name="last">Whether it is the file's last record.</param>
    public void WriteRecord(RecordKind kind, ReadOnlySpan<byte> plaintext, bool last)
    {
        if (Ended)
        {
            throw new InvalidOperationException("The encrypted file's last record has been written already.");
        }

        if (plaintext.Length > EncryptedFile.MaxRecordLength)
        {
            throw new ArgumentException($"A record holds at most {EncryptedFile.MaxRecordLength} bytes.", nameof(plaintext));
        }

        // The record numbered uint.MaxValue can only be the last, as the decrypter reads it: after it
        // the number would wrap round, and a nonce come again.
        if (_counter > uint.MaxValue || (_counter == uint.MaxValue && !last))
        {
            throw new InvalidOperationException("The encrypted file has as many records as it can have.");
        }

        byte type = (byte)((byte)kind | (last ? EncryptedFile.Last : 0));
        byte[] record = new byte[EncryptedFile.RecordHeaderLength + plaintext.Length + EncryptedFile.TagLength];
        BinaryPrimitives.WriteInt32BigEndian(record, plaintext.Length);
        record[4] = type;
        _aes.Encrypt(
            EncryptedFile.Nonce(_noncePrefix, (uint)_counter, last),
            plaintext,
            record.AsSpan(EncryptedFile.RecordHeaderLength, plaintext.Length),
            record.AsSpan(EncryptedFile.RecordHeaderLength + plaintext.Length),
            EncryptedFile.AssociatedData(_headerHash, type, plaintext.Length));
        _output.Write(record);
        _counter++;
        Ended = last;
    }

    /// <summary>Forgets the content key; the output is the caller's.</summary>
    public void Dispose() => _aes.Dispose();
}
