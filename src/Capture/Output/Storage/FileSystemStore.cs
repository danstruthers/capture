using System.Security.Cryptography;

namespace Capture.Output.Storage;

/// <summary>
/// A folder on this PC, or on a share (<c>\\server\share\path</c>), as --copy-to's destination.
/// <para>
/// A file is copied to a temporary name there (<c>name.mp4.copying</c>), its SHA-256 worked out as
/// it is read here (<see cref="VerifyingFileStream"/>) and written to the disk; the copy is read
/// back and must have the same size and SHA-256. Only then is it renamed to its own name, which
/// never replaces a file: if one has the name by then, the copy is deleted and the name is taken.
/// An event log is written the same way, and replaces one of its name. A folder keeps no SHA-256
/// beside a file, so whether a file there is a recording is told by reading it back
/// (<see cref="Sha256Of"/>).
/// </para>
/// <para>
/// With --copy-user (<see cref="ShareLogin"/>), the share is connected to as that account before
/// the folder is used, and again after the folder could not be reached; the connection is ended
/// when the store is disposed. The password is never logged.
/// </para>
/// </summary>
internal sealed class FileSystemStore : IRecordingStore
{
    private const string TemporaryExtension = ".copying";
    private const int CopyBufferSize = 1 << 20;

    private readonly string _folder;
    private readonly ShareLogin? _login;
    private bool _connected;

    /// <param name="folder">The folder, as a full path.</param>
    /// <param name="login">The account to connect to the share as (--copy-user), or null to use the process's own.</param>
    public FileSystemStore(string folder, ShareLogin? login = null)
    {
        _folder = folder;
        _login = login;
    }

    /// <summary>
    /// Called with the temporary copy at the destination once it is written, before it is checked:
    /// for a test to spoil it.
    /// </summary>
    internal Action<string>? AfterCopy { get; init; }

    /// <inheritdoc/>
    public string Description => _folder;

    /// <inheritdoc/>
    public string Kind => StartupNotices.IsNetworkFolder(_folder) ? "a share" : "a folder";

    /// <inheritdoc/>
    public string Where(string name) => Path.Combine(_folder, name);

    /// <inheritdoc/>
    public string? Check(CancellationToken cancel)
    {
        if (Connect() is { } refused)
        {
            return refused;
        }

        try
        {
            Directory.CreateDirectory(_folder);
            string probe = Path.Combine(_folder, $"capture-write-test-{Environment.ProcessId}.tmp");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return null;
        }
        catch (Exception ex) when (IsFileProblem(ex))
        {
            Disconnect(); // connected again before the next try
            return Redact(ex.Message);
        }
    }

    /// <inheritdoc/>
    public string? Reach(CancellationToken cancel)
    {
        if (Connect() is { } refused)
        {
            return refused;
        }

        try
        {
            Directory.CreateDirectory(_folder);
            return null;
        }
        catch (Exception ex) when (IsFileProblem(ex))
        {
            Disconnect();
            return Redact(ex.Message);
        }
    }

    /// <inheritdoc/>
    public StoredObject? Find(string name, CancellationToken cancel)
    {
        var file = new FileInfo(Where(name));
        return file.Exists ? new StoredObject(file.Length, null) : null;
    }

    /// <inheritdoc/>
    public string? Sha256Of(string name, CancellationToken cancel)
    {
        try
        {
            return Sha256(Where(name), cancel);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public byte[]? ReadLog(string name, CancellationToken cancel)
    {
        try
        {
            return File.ReadAllBytes(Where(name));
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public StoreOutcome Store(string name, LocalRecording file, CancellationToken cancel)
    {
        string target = Where(name);
        string temporary = target + TemporaryExtension;
        try
        {
            using (var input = new VerifyingFileStream(file))
            using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize))
            {
                byte[] buffer = new byte[CopyBufferSize];
                int read;
                while ((read = input.Read(buffer)) > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                }

                output.Flush(flushToDisk: true);
            }

            AfterCopy?.Invoke(temporary);
            long copied = new FileInfo(temporary).Length;
            if (copied != file.Bytes || !Sha256(temporary, cancel).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new StoreException($"the copy read back from {_folder} does not match it ({copied} bytes of {file.Bytes}, or a different SHA-256).");
            }

            try
            {
                File.Move(temporary, target, overwrite: false);
            }
            catch (IOException) when (File.Exists(target))
            {
                return StoreOutcome.NameTaken; // made meanwhile, by another capture client
            }

            return StoreOutcome.Stored;
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    /// <inheritdoc/>
    public void StoreLog(string name, byte[] content, CancellationToken cancel)
    {
        string target = Where(name);
        if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(content))
        {
            return;
        }

        string temporary = target + TemporaryExtension;
        try
        {
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                file.Write(content);
                file.Flush(flushToDisk: true);
            }

            if (!File.ReadAllBytes(temporary).AsSpan().SequenceEqual(content))
            {
                throw new StoreException($"the copy of the event log read back from {_folder} does not match it.");
            }

            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    /// <summary>Ends the connection to the share that --copy-user made, if there is one.</summary>
    public void Dispose() => Disconnect();

    private static bool IsFileProblem(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static string Sha256(string path, CancellationToken cancel)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize, FileOptions.SequentialScan);
        byte[] buffer = new byte[CopyBufferSize];
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            cancel.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"{path} could not be deleted: {ex.Message}");
        }
    }

    /// <summary>Null if there is no account to connect as, or it is connected; otherwise why it could not be.</summary>
    private string? Connect()
    {
        if (_login is null || _connected)
        {
            return null;
        }

        int error = _login.Connector.Connect(_login.Share, _login.User, _login.Password);
        if (error != 0)
        {
            return Redact($"{_login.Share} could not be connected to as {_login.User}: {WindowsShareConnector.Describe(error)}");
        }

        _connected = true;
        return null;
    }

    /// <summary>
    /// Ends the connection <see cref="Connect"/> made, if there is one: before a retry connects again,
    /// so that a failed retry leaves no connection behind that <see cref="Dispose"/> would not end.
    /// </summary>
    private void Disconnect()
    {
        if (_connected && _login is not null)
        {
            _login.Connector.Disconnect(_login.Share);
        }

        _connected = false;
    }

    private string Redact(string text) => StoreErrors.Redact(text, _login?.Password);
}
