namespace Capture.Output;

/// <summary>
/// Where <see cref="FragmentedMp4Writer"/> puts a file's bytes: on the disk as they are
/// (<see cref="PlainFileSink"/>), or encrypted (<see cref="EncryptedFileSink"/>). The writer adds
/// bytes at the end, then, once it is finished, replaces a few it wrote earlier (the lengths in the
/// header), and finishes. Calls come one at a time, though not always from the same thread.
/// </summary>
internal interface IRecordingSink : IDisposable
{
    /// <summary>Adds the bytes at the end, and hands them to Windows, so that they survive the process.</summary>
    void Append(ReadOnlySpan<byte> bytes);

    /// <summary>Replaces bytes added already, from <paramref name="offset"/>; only between the last <see cref="Append"/> and <see cref="Finish"/>.</summary>
    void Patch(long offset, ReadOnlySpan<byte> bytes);

    /// <summary>Makes the file complete. Disposing without finishing leaves it as a file that was never finished.</summary>
    void Finish();
}

/// <summary>A recording file as it is: the bytes go to the disk as they come, and a patch overwrites them in place.</summary>
internal sealed class PlainFileSink(FileStream file) : IRecordingSink
{
    /// <inheritdoc/>
    public void Append(ReadOnlySpan<byte> bytes)
    {
        file.Write(bytes);
        file.Flush();
    }

    /// <inheritdoc/>
    public void Patch(long offset, ReadOnlySpan<byte> bytes)
    {
        long end = file.Position;
        file.Seek(offset, SeekOrigin.Begin);
        file.Write(bytes);
        file.Seek(end, SeekOrigin.Begin);
    }

    /// <inheritdoc/>
    public void Finish() => file.Flush();

    /// <summary>Closes the file.</summary>
    public void Dispose() => file.Dispose();
}

/// <summary>
/// A recording file encrypted as it is written (<see cref="EncryptedFile"/>): each piece added is
/// a data record (split at <see cref="EncryptedFile.MaxRecordLength"/>), and nothing written is ever
/// written again. The patches are kept, and finishing writes them as the file's last record, for
/// decrypting to apply. A file never finished has no last record, and decrypts as unfinished.
/// </summary>
internal sealed class EncryptedFileSink : IRecordingSink
{
    private readonly FileStream _file;
    private readonly EncryptedFileWriter _writer;
    private readonly List<(long Offset, byte[] Bytes)> _patches = [];
    private long _length; // the plaintext added so far

    /// <summary>Writes the encrypted file's header to <paramref name="file"/>, with a new content key.</summary>
    public EncryptedFileSink(FileStream file, EncryptionRecipient recipient)
    {
        _file = file;
        _writer = new EncryptedFileWriter(file, recipient);
        _file.Flush();
    }

    /// <inheritdoc/>
    public void Append(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            int length = Math.Min(bytes.Length, EncryptedFile.MaxRecordLength);
            _writer.WriteRecord(RecordKind.Data, bytes[..length], last: false);
            bytes = bytes[length..];
            _length += length;
        }

        _file.Flush();
    }

    /// <inheritdoc/>
    public void Patch(long offset, ReadOnlySpan<byte> bytes)
    {
        if (offset < 0 || offset + bytes.Length > _length)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), $"A patch can only replace bytes written already ({_length}).");
        }

        _patches.Add((offset, bytes.ToArray()));
    }

    /// <inheritdoc/>
    public void Finish()
    {
        _writer.WriteRecord(RecordKind.Patches, EncryptedFile.EncodePatches(_patches), last: true);
        _file.Flush();
    }

    /// <summary>Forgets the key and closes the file.</summary>
    public void Dispose()
    {
        _writer.Dispose();
        _file.Dispose();
    }
}
