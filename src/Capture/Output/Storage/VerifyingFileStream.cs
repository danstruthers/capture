using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Capture.Output.Storage;

/// <summary>
/// A local recording file read for storing, which works out its SHA-256 as it is read and checks
/// it against the one expected (<see cref="LocalRecording"/>). The check is made before the read
/// that hands over the file's last bytes returns: if it fails, that read throws
/// <see cref="LocalFileChangedException"/> instead, so an upload never gets the whole file, and the
/// destination never makes an object of it. So does every read after it (<see cref="Mismatched"/>).
/// <para>
/// The file is opened so that nobody can write to it while it is read. The stream can be seeked,
/// as the SDKs do to send a part again: bytes read again are not hashed again, and bytes skipped
/// are read and hashed from the file before the read goes on, so the SHA-256 is always that of the
/// file from its start. It is <see cref="LocalRecording.Bytes"/> long; a file that turns out
/// shorter or longer is not the one expected either.
/// </para>
/// </summary>
internal sealed class VerifyingFileStream : Stream
{
    private const int BufferSize = 1 << 20;

    private readonly SafeFileHandle _file;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly LocalRecording _expected;
    private long _position;
    private long _hashedTo; // the bytes before this have been hashed, in order
    private bool _checked;

    /// <summary>Opens the file for reading, and for nobody to write to while it is open.</summary>
    public VerifyingFileStream(LocalRecording expected)
    {
        _expected = expected;
        _file = File.OpenHandle(expected.Path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
    }

    /// <summary>Whether what was read turned out not to be the file expected; every read throws once it has.</summary>
    public bool Mismatched { get; private set; }

    /// <summary>Whether the whole file has been read and found to be the file expected.</summary>
    public bool Verified => _checked && !Mismatched;

    /// <inheritdoc/>
    public override bool CanRead => true;

    /// <inheritdoc/>
    public override bool CanSeek => true;

    /// <inheritdoc/>
    public override bool CanWrite => false;

    /// <inheritdoc/>
    public override long Length => _expected.Bytes;

    /// <inheritdoc/>
    public override long Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    /// <summary>The exception a mismatch throws, for people.</summary>
    public LocalFileChangedException Mismatch() =>
        new($"{System.IO.Path.GetFileName(_expected.Path)} is not the file it was when it was finished: its size or SHA-256 differs.");

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc/>
    public override int Read(Span<byte> buffer)
    {
        if (Mismatched)
        {
            throw Mismatch();
        }

        if (_position >= _expected.Bytes || buffer.IsEmpty)
        {
            if (!_checked && _hashedTo == _expected.Bytes)
            {
                CheckWhole(); // an empty file
            }

            return 0;
        }

        HashUpTo(_position); // bytes a seek skipped
        int wanted = (int)Math.Min(buffer.Length, _expected.Bytes - _position);
        int read = RandomAccess.Read(_file, buffer[..wanted], _position);
        if (read == 0)
        {
            Failed(); // shorter than it was
        }

        long end = _position + read;
        if (end > _hashedTo)
        {
            _hash.AppendData(buffer[(int)(_hashedTo - _position)..read]);
            _hashedTo = end;
            if (end == _expected.Bytes)
            {
                CheckWhole();
            }
        }

        _position = end;
        return read;
    }

    /// <inheritdoc/>
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Read(buffer.Span));
    }

    /// <inheritdoc/>
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) =>
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => _expected.Bytes + offset,
        };

    /// <inheritdoc/>
    public override void Flush()
    {
    }

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _file.Dispose();
            _hash.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>Hashes the bytes from where hashing got to up to <paramref name="position"/>, read from the file.</summary>
    private void HashUpTo(long position)
    {
        if (position <= _hashedTo)
        {
            return;
        }

        byte[] buffer = new byte[(int)Math.Min(BufferSize, position - _hashedTo)];
        while (_hashedTo < position)
        {
            int read = RandomAccess.Read(_file, buffer.AsSpan(0, (int)Math.Min(buffer.Length, position - _hashedTo)), _hashedTo);
            if (read == 0)
            {
                Failed();
            }

            _hash.AppendData(buffer, 0, read);
            _hashedTo += read;
        }
    }

    /// <summary>At the end of the file: it must be no longer than expected, and of the SHA-256 expected.</summary>
    private void CheckWhole()
    {
        _checked = true;
        string sha256 = Convert.ToHexStringLower(_hash.GetCurrentHash());
        if (RandomAccess.GetLength(_file) != _expected.Bytes || !sha256.Equals(_expected.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            Failed();
        }
    }

    private void Failed()
    {
        Mismatched = true;
        throw Mismatch();
    }
}
