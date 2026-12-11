using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Capture.Output.Storage;

namespace Capture.Output;

/// <summary>What --copy-mode does with a recording file once its copy at --copy-to has been checked.</summary>
internal enum OffloadMode
{
    /// <summary>The local file and its event log are deleted.</summary>
    Move,

    /// <summary>The local file and its event log are kept, for --keep-days and --max-folder-gb to delete in time.</summary>
    Copy,
}

/// <summary>Where a file was moved to off this PC, and its size.</summary>
/// <param name="Path">Where it is now: a path, or an address such as s3://bucket/prefix/take.mp4 (<see cref="IRecordingStore.Where"/>).</param>
internal sealed record MovedFile(string Path, long Bytes);

/// <summary>How the offloading (--copy-to) is doing, for GET /health and GET /metrics.</summary>
/// <param name="Destination">Where the files go (<see cref="IRecordingStore.Description"/>), without anything secret.</param>
/// <param name="Waiting">The finished files that have not been offloaded yet.</param>
/// <param name="OldestWait">How long the file that has waited longest has waited, in this run; zero when none waits.</param>
/// <param name="Offloaded">The files this run has offloaded.</param>
/// <param name="LastError">Why the last try failed, while a file it was about still waits; null otherwise.</param>
internal sealed record OffloadStatus(string Destination, OffloadMode Mode, int Waiting, TimeSpan OldestWait, int Offloaded, string? LastError);

/// <summary>
/// Moves (or copies) each finished recording file, with its event log, to another folder, a share
/// or cloud storage (--copy-to, an <see cref="IRecordingStore"/>), so that recordings reach central
/// storage without anyone downloading them.
/// <para>
/// A file is queued when the recorder has finished it and its event log
/// (<see cref="Mp4Recorder.FileFinished"/>), and at startup, files that an earlier run finished but
/// did not offload: those of this program's names in its folder (<see cref="RecordingNames.Makes"/>)
/// whose event log says they are finished, and none being written. Each file is stored as a new
/// object under its own name, checked against the SHA-256 its event log recorded as it is read,
/// and by the store as it can (<see cref="IRecordingStore.Store"/>); only then is its event log
/// put beside it, and the local files deleted (with <see cref="OffloadMode.Copy"/>, kept). A name
/// the destination has already, for a different file, gets a number: <c>name (2).mp4</c>; a file
/// that is there already, the same size and SHA-256 (an earlier try stored it and stopped before
/// deleting it here), counts as done. The local copy is never deleted unless the copy at the
/// destination has been checked.
/// </para>
/// <para>
/// An encrypted file (--encrypt-to, <c>name.mp4.enc</c>) and its encrypted log are moved the same
/// way, but this PC cannot read the log: a file an earlier run left counts as finished when it has
/// its last record (<see cref="EncryptedFile.IsComplete"/>) and a log beside it, and the copy is
/// checked against the SHA-256 of the file as it is here, not against the one in the log.
/// </para>
/// <para>
/// Threads: the copying is done on a thread of its own, so a slow or unreachable destination never
/// holds up the recording. A destination that cannot be reached (a share offline, a full disk,
/// access denied, no network) is tried again after a wait that grows to ten minutes
/// (<see cref="Backoff"/>); so is a file that failed on its own. Problems are logged once, until
/// offloading works again, and each file offloaded is logged. Stopping cancels what the store is
/// doing once <see cref="DrainTime"/> is up. <c>_lock</c> guards the queue; no file is touched
/// under it.
/// </para>
/// </summary>
internal sealed class RecordingOffload : IDisposable
{
    /// <summary>The longest any name gets a number for: name (2).mp4 up to this.</summary>
    private const int MaxNameNumber = 999;

    private const int ReadBufferSize = 1 << 20;

    /// <summary>The wait after the first failure; it doubles after each one that follows, up to <see cref="MaxRetry"/>.</summary>
    internal static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(10);

    /// <summary>The longest wait between tries.</summary>
    internal static readonly TimeSpan MaxRetry = TimeSpan.FromMinutes(10);

    private readonly object _lock = new();
    private readonly List<Pending> _waiting = [];
    private readonly Dictionary<string, MovedFile> _moved = new(StringComparer.OrdinalIgnoreCase);
    private readonly IRecordingStore _store;
    private readonly string _folder;
    private readonly OffloadMode _mode;
    private readonly Func<TimeSpan> _clock;
    private readonly AutoResetEvent _wake = new(false);
    private readonly CancellationTokenSource _cancel = new();
    private readonly Thread? _thread;
    private Backoff _reach; // the destination as a whole
    private string? _outage; // the problem logged, until offloading works again
    private int _offloaded;
    private bool _stopping;
    private bool _disposed;

    /// <param name="store">Where the files go. The offload takes it over, and disposes of it when it is disposed.</param>
    /// <param name="folder">The folder the recordings are written to (<see cref="Mp4Recorder.Folder"/>).</param>
    /// <param name="isRecording">Whether a file is one of the recorder's (<see cref="Mp4Recorder.IsRecordingFile"/>).</param>
    /// <param name="inUse">The files being written now, which the look for files left by an earlier run passes over.</param>
    /// <param name="start">Whether to start the thread that copies; tests call <see cref="RunOnce"/> themselves instead.</param>
    /// <param name="clock">The time, for the waits between tries: from a <see cref="Stopwatch"/> unless a test says otherwise.</param>
    public RecordingOffload(
        IRecordingStore store,
        OffloadMode mode,
        string folder,
        Func<string, bool> isRecording,
        Func<IEnumerable<string>> inUse,
        bool start = true,
        Func<TimeSpan>? clock = null)
    {
        _store = store;
        _mode = mode;
        _folder = folder;
        Stopwatch sinceStart = Stopwatch.StartNew();
        _clock = clock ?? (() => sinceStart.Elapsed);
        _reach = new Backoff(FirstRetry, MaxRetry);

        IReadOnlyList<string> left = FindLeftovers(isRecording, inUse);
        foreach (string path in left)
        {
            Enqueue(path);
        }

        if (start)
        {
            Log.Info(_mode == OffloadMode.Move
                ? $"Finished recordings are moved to {store.Description} ({store.Kind}), each checked against its SHA-256 before it is deleted here."
                : $"Finished recordings are copied to {store.Description} ({store.Kind}), each checked against its SHA-256; they are kept here as well.");
            if (left.Count > 0)
            {
                Log.Info(left.Count == 1 ? $"1 recording an earlier run finished in {folder} goes first." : $"{left.Count} recordings an earlier run finished in {folder} go first.");
            }

            _thread = new Thread(Run) { IsBackground = true, Name = "recording-offload" };
            _thread.Start();
        }
    }

    /// <summary>How long stopping waits for the files still waiting to be offloaded, before leaving them for the next start.</summary>
    internal TimeSpan DrainTime { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Raised on the copying thread after a file has been offloaded.</summary>
    public event Action? Changed;

    /// <summary>The files waiting to be offloaded, which retention leaves alone until they are.</summary>
    public IReadOnlyList<string> Waiting
    {
        get
        {
            lock (_lock)
            {
                return [.. _waiting.Select(pending => pending.Path)];
            }
        }
    }

    /// <summary>"moved" or "copied".</summary>
    private string Done => _mode == OffloadMode.Move ? "moved" : "copied";

    /// <summary>Where the files go, for messages.</summary>
    private string Destination => _store.Description;

    /// <summary>Queues a finished file (<see cref="Mp4Recorder.FileFinished"/>) to be offloaded, with its event log.</summary>
    public void Enqueue(string path)
    {
        lock (_lock)
        {
            if (_disposed || _waiting.Exists(pending => pending.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
            {
                return; // stopped: the next start finds it
            }

            _waiting.Add(new Pending(path, _clock(), new Backoff(FirstRetry, MaxRetry)));
            _wake.Set();
        }
    }

    /// <summary>Where a file of this run was moved to, or null if it was not (or was only copied).</summary>
    public MovedFile? MovedTo(string path)
    {
        lock (_lock)
        {
            return _moved.GetValueOrDefault(path);
        }
    }

    /// <summary>How the offloading is doing now.</summary>
    public OffloadStatus GetStatus()
    {
        lock (_lock)
        {
            TimeSpan now = _clock();
            TimeSpan oldest = _waiting.Count == 0 ? TimeSpan.Zero : now - _waiting.Min(pending => pending.Queued);
            string? error = _waiting.Where(pending => pending.Error is not null).MaxBy(pending => pending.FailedAt)?.Error;
            return new OffloadStatus(Destination, _mode, _waiting.Count, oldest, _offloaded, error);
        }
    }

    /// <summary>
    /// Offloads every file that is due now: all of them, unless a failure says to wait. A file that
    /// fails waits on its own; a destination that cannot be reached holds them all up.
    /// </summary>
    internal void RunOnce()
    {
        TimeSpan now = _clock();
        Pending[] due;
        lock (_lock)
        {
            if (_reach.IsWaiting(now))
            {
                return;
            }

            due = [.. _waiting.Where(pending => pending.DueAt(now) <= now)];
        }

        if (due.Length == 0)
        {
            return;
        }

        if (Reach() is { } unreachable)
        {
            lock (_lock)
            {
                _reach.Failed(now);
                foreach (Pending pending in due)
                {
                    pending.Blocked(now, unreachable);
                }
            }

            Report($"{unreachable} {Files(due.Length)} {(due.Length == 1 ? "waits" : "wait")} in {_folder}, to be {Done} once it can be reached.");
            return;
        }

        lock (_lock)
        {
            _reach.Succeeded();
        }

        foreach (Pending pending in due)
        {
            if (_cancel.IsCancellationRequested)
            {
                return;
            }

            Offload(pending);
        }
    }

    /// <summary>
    /// Stops: waits a while (<see cref="DrainTime"/>) for the files still waiting, if the destination
    /// can be reached, then cancels what the store is doing and leaves the rest, which the next
    /// start picks up. The store is disposed of once the thread has stopped.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _stopping = true;
        }

        _wake.Set();
        if (_thread is not null && !_thread.Join(DrainTime))
        {
            _cancel.Cancel();
            _wake.Set();
            if (!Threads.Stop(_thread, TimeSpan.FromSeconds(2), "leaving its copy unfinished"))
            {
                return; // the thread may still use what follows
            }
        }

        int left = Waiting.Count;
        if (left > 0 && _thread is not null)
        {
            Log.Info($"{Files(left)} {(left == 1 ? "waits" : "wait")} in {_folder} to be {Done} to {Destination} at the next start.");
        }

        lock (_lock)
        {
            _disposed = true;
            _wake.Dispose();
        }

        _cancel.Dispose();
        _store.Dispose();
    }

    private static string Files(int count) => count == 1 ? "1 finished recording" : $"{count} finished recordings";

    private static string Megabytes(long bytes) => $"{bytes / 1_048_576.0:0.0} MB";

    /// <summary>The files an earlier run finished and did not offload, oldest first: see the class remarks.</summary>
    private IReadOnlyList<string> FindLeftovers(Func<string, bool> isRecording, Func<IEnumerable<string>> inUse)
    {
        try
        {
            var writing = new HashSet<string>(inUse(), StringComparer.OrdinalIgnoreCase);
            return [.. new DirectoryInfo(_folder).EnumerateFiles()
                .Where(file => isRecording(file.FullName) && !writing.Contains(file.FullName) && IsFinished(file.FullName))
                .OrderBy(file => file.LastWriteTimeUtc)
                .Select(file => file.FullName)];
        }
        catch (DirectoryNotFoundException)
        {
            return []; // nothing recorded there yet
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"The recordings in {_folder} could not be looked at for any an earlier run did not offload: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Whether the recording file's event log says it is finished: one being written (by this run
    /// or another capture client), or without a log, is not.
    /// </summary>
    private static bool IsFinished(string file)
    {
        // An encrypted file's log cannot be read here: the file itself says whether it was finished.
        if (EncryptedFile.IsEncrypted(file))
        {
            return File.Exists(RecordingJournal.PathFor(file)) && EncryptedFile.IsComplete(file);
        }

        try
        {
            return ReadJournal(file) is { Finished: true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The copying thread: offloads what is due, then sleeps until the next file is queued or a wait is over.</summary>
    private void Run()
    {
        CheckDestination();
        while (!_cancel.IsCancellationRequested)
        {
            RunOnce();
            TimeSpan? wait;
            lock (_lock)
            {
                wait = UntilDueLocked();
                if (_stopping && wait != TimeSpan.Zero)
                {
                    return; // nothing more can be done now: the rest is for the next start
                }
            }

            if (wait != TimeSpan.Zero)
            {
                _wake.WaitOne(wait ?? Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>How long until a file is due: zero if one is now, null if none waits.</summary>
    private TimeSpan? UntilDueLocked()
    {
        if (_waiting.Count == 0)
        {
            return null;
        }

        TimeSpan now = _clock();
        TimeSpan due = _waiting.Min(pending => pending.DueAt(now));
        if (_reach.IsWaiting(now) && _reach.DueAt > due)
        {
            due = _reach.DueAt;
        }

        return due > now ? due - now : TimeSpan.Zero;
    }

    /// <summary>At startup: says now, rather than at the first file, whether the destination can be written.</summary>
    private void CheckDestination()
    {
        string? problem;
        try
        {
            problem = _store.Check(_cancel.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (problem is not null)
        {
            lock (_lock)
            {
                _reach.Failed(_clock());
            }

            Report($"Recordings cannot be {Done} to {Destination} now: {WithStop(problem)} They wait in {_folder}, and are {Done} once it can be reached (tried again after a wait that grows to 10 minutes, and at the next start).");
        }
    }

    /// <summary>Null if the destination can be reached; otherwise why not.</summary>
    private string? Reach()
    {
        try
        {
            return _store.Reach(_cancel.Token) is { } problem ? $"{Destination} cannot be reached: {WithStop(problem)}" : null;
        }
        catch (OperationCanceledException)
        {
            return $"{Destination} was not reached: the capture client is stopping.";
        }
    }

    /// <summary>A reason, ending with a full stop, for a sentence to follow it.</summary>
    private static string WithStop(string text) => text.EndsWith('.') ? text : text + ".";

    /// <summary>Offloads one file; on failure, it waits for its next try, or is given up on if it never can be.</summary>
    private void Offload(Pending pending)
    {
        string name = Path.GetFileName(pending.Path);
        try
        {
            if (!File.Exists(pending.Path))
            {
                Forget(pending);
                Log.Warn($"{name} is no longer in {_folder}, so it cannot be {Done} to {Destination}.");
                return;
            }

            (string target, long bytes, bool renamed) = Transfer(pending.Path, _cancel.Token);
            lock (_lock)
            {
                _waiting.Remove(pending);
                _offloaded++;
                if (_mode == OffloadMode.Move)
                {
                    _moved[pending.Path] = new MovedFile(_store.Where(target), bytes);
                }
            }

            if (_outage is not null)
            {
                _outage = null;
                Log.Info($"Recordings are {Done} to {Destination} again.");
            }

            string newName = renamed ? $" as {target}, since a different file of that name is there" : string.Empty;
            Log.Info($"{(_mode == OffloadMode.Move ? "Moved" : "Copied")} {name} ({Megabytes(bytes)}) and its event log to {Destination}{newName}.");
            Changed?.Invoke();
        }
        catch (OperationCanceledException)
        {
            // Stopping: the file stays here, for the next start.
        }
        catch (NotTheRecordedFileException ex)
        {
            Forget(pending);
            Log.Error(ex.Message);
        }
        catch (Exception ex)
        {
            // A store says what went wrong as an IOException (StoreException); anything else from an SDK
            // is a failure of this file too, and never ends the thread.
            if (!File.Exists(pending.Path))
            {
                Forget(pending);
                Log.Warn($"{name} is no longer in {_folder}, so it cannot be {Done} to {Destination}.");
                return;
            }

            string reason = ex is IOException or UnauthorizedAccessException ? ex.Message : StoreErrors.FirstLine(ex.Message);
            string problem = $"{name} could not be {Done} to {Destination}: {WithStop(reason)}";
            lock (_lock)
            {
                TimeSpan now = _clock();
                pending.Failed(now, problem);
            }

            Report($"{problem} It stays in {_folder}, and is tried again later.");
            if (ex is not (IOException or UnauthorizedAccessException))
            {
                Log.Debug($"{name}: {ex}");
            }
        }
    }

    private void Forget(Pending pending)
    {
        lock (_lock)
        {
            _waiting.Remove(pending);
        }
    }

    /// <summary>Logs a problem as a warning, unless one has been logged since offloading last worked.</summary>
    private void Report(string message)
    {
        if (_outage is null)
        {
            _outage = message;
            Log.Warn(message);
        }
        else
        {
            Log.Debug(message);
        }
    }

    /// <summary>
    /// Stores the file and its event log at the destination, and deletes the local ones in
    /// <see cref="OffloadMode.Move"/>. Returns its name there, its size, and whether its name had to
    /// get a number there.
    /// </summary>
    private (string Name, long Bytes, bool Renamed) Transfer(string local, CancellationToken cancel)
    {
        string journalPath = RecordingJournal.PathFor(local);
        Journal? journal = ReadJournal(local);
        long bytes = new FileInfo(local).Length;
        string? sha256 = journal?.Sha256; // otherwise worked out when it is needed
        string Expected() => sha256 ??= Sha256Of(local, cancel);

        string name = Place(local, bytes, journal, Expected, cancel);
        if (journal is not null)
        {
            _store.StoreLog(RecordingJournal.PathFor(name), journal.Content, cancel);
        }

        if (_mode == OffloadMode.Move)
        {
            File.Delete(local);
            if (journal is not null)
            {
                // On its own: the recording is moved by now, whatever becomes of its event log here
                // (a copy of which is at the destination).
                try
                {
                    File.Delete(journalPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warn($"{Path.GetFileName(journalPath)} could not be deleted from {_folder} after its recording was moved ({ex.Message}); it can be deleted by hand.");
                }
            }
        }

        return (name, bytes, !name.Equals(Path.GetFileName(local), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Finds the file's name at the destination and stores it under that name: its own, unless a
    /// different file has it. If the file is there already (an earlier try stored it and stopped
    /// before deleting it here), it is not stored again.
    /// </summary>
    private string Place(string local, long bytes, Journal? journal, Func<string> expected, CancellationToken cancel)
    {
        (string stem, string extension) = RecordingNames.Split(Path.GetFileName(local));
        for (int number = 1; number <= MaxNameNumber; number++)
        {
            string name = number == 1 ? $"{stem}{extension}" : $"{stem} ({number}){extension}";
            string logName = RecordingJournal.PathFor(name);
            StoredObject? found = _store.Find(name, cancel);
            if (found is null)
            {
                // A log without its file: this one's, from a try that stopped before the file was stored, or another file's.
                if (_store.ReadLog(logName, cancel) is { } log && (journal is null || !log.AsSpan().SequenceEqual(journal.Content)))
                {
                    continue;
                }

                var file = new LocalRecording(local, bytes, expected(), RecordingStores.ContentTypeOf(local));
                try
                {
                    if (_store.Store(name, file, cancel) == StoreOutcome.Stored)
                    {
                        return name;
                    }
                }
                catch (LocalFileChangedException) when (journal?.Sha256 is not null)
                {
                    throw new NotTheRecordedFileException(
                        $"{Path.GetFileName(local)} is not the file its event log describes (its size or SHA-256 differs from the one recorded), so it is left in {_folder} and not {Done} to {Destination}.");
                }

                found = _store.Find(name, cancel); // made meanwhile: this file, or another
                if (found is null)
                {
                    continue;
                }
            }

            if (found.Bytes == bytes && IsSame(name, found, logName, journal, expected, cancel))
            {
                return name;
            }
        }

        throw new IOException($"{Destination} has {MaxNameNumber} files called {stem}{extension} or with a number added.");
    }

    /// <summary>
    /// Whether the object at the destination, of the same size, is this file: by the SHA-256 stored
    /// with it, or, where the store keeps none (a folder), by reading it back. In copy mode an event
    /// log there the same as this file's is enough instead of reading it (it holds the SHA-256 the
    /// copy was checked against when it was made), so that the files kept here are not read again
    /// at every start; before the local file is deleted, the copy itself is checked. An encrypted
    /// log cannot be read here, but it is only put beside the copy once the copy has been checked,
    /// and no two are the same.
    /// </summary>
    private bool IsSame(string name, StoredObject found, string logName, Journal? journal, Func<string> expected, CancellationToken cancel)
    {
        if (journal?.Sha256 is { } recorded && found.Sha256 is { } stored)
        {
            return stored.Equals(recorded, StringComparison.OrdinalIgnoreCase);
        }

        if (_mode == OffloadMode.Copy && journal is not null && (journal.Sha256 is not null || EncryptedFile.IsEncrypted(name))
            && _store.ReadLog(logName, cancel) is { } log && log.AsSpan().SequenceEqual(journal.Content))
        {
            return true;
        }

        return (found.Sha256 ?? _store.Sha256Of(name, cancel))?.Equals(expected(), StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>The SHA-256 of a local file, in lower-case hex.</summary>
    private static string Sha256Of(string path, CancellationToken cancel)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, ReadBufferSize, FileOptions.SequentialScan);
        byte[] buffer = new byte[ReadBufferSize];
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            cancel.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>
    /// The event log of a recording file, as it is on the disk: its bytes, whether the file was
    /// finished, and the SHA-256 recorded then. Null if there is none; an unreadable log counts as
    /// unfinished, without a SHA-256.
    /// </summary>
    private static Journal? ReadJournal(string file)
    {
        string path = RecordingJournal.PathFor(file);
        byte[] content;
        try
        {
            content = File.ReadAllBytes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }

        if (EncryptedFile.IsEncrypted(path))
        {
            return new Journal(content, false, null); // only its private key's holder can read it
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(content);
            JsonElement root = document.RootElement;
            bool finished = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("finished", out JsonElement at) && at.ValueKind == JsonValueKind.String;
            string? sha256 = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("sha256", out JsonElement hash) && hash.ValueKind == JsonValueKind.String ? hash.GetString() : null;
            return new Journal(content, finished, sha256);
        }
        catch (JsonException)
        {
            return new Journal(content, false, null);
        }
    }

    /// <summary>A file waiting to be offloaded. Used under the offloader's lock.</summary>
    /// <param name="queued">When it was queued, by the offloader's clock.</param>
    /// <param name="retry">When it may be tried again after it failed on its own.</param>
    private sealed class Pending(string path, TimeSpan queued, Backoff retry)
    {
        private Backoff _retry = retry;

        /// <summary>The file to offload, a full path.</summary>
        public string Path { get; } = path;

        /// <summary>When it was queued, by the offloader's clock.</summary>
        public TimeSpan Queued { get; } = queued;

        /// <summary>Why its last try failed; null if none has.</summary>
        public string? Error { get; private set; }

        /// <summary>When its last try failed.</summary>
        public TimeSpan FailedAt { get; private set; }

        /// <summary>When it may be tried again: <paramref name="now"/> unless it is waiting after a failure of its own.</summary>
        public TimeSpan DueAt(TimeSpan now) => _retry.IsWaiting(now) ? _retry.DueAt : now;

        /// <summary>It failed with the destination, which says when everything may be tried again: it waits only for that.</summary>
        public void Blocked(TimeSpan now, string error)
        {
            Error = error;
            FailedAt = now;
        }

        /// <summary>It failed on its own: it waits longer after each failure.</summary>
        public void Failed(TimeSpan now, string error)
        {
            _retry.Failed(now);
            Blocked(now, error);
        }
    }

    /// <param name="Content">The log's bytes, which are copied as they are.</param>
    /// <param name="Finished">Whether the log says the file was finished.</param>
    /// <param name="Sha256">The file's SHA-256 as the log recorded it when it was finished; null if it has none.</param>
    private sealed record Journal(byte[] Content, bool Finished, string? Sha256);

    /// <summary>The local file is not what its event log says was recorded, so it is never offloaded.</summary>
    private sealed class NotTheRecordedFileException(string message) : Exception(message);
}
