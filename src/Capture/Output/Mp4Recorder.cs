using System.Diagnostics;
using System.Runtime.InteropServices;
using Capture.Audio;
using Capture.Interop;
using Capture.Video;

namespace Capture.Output;

/// <summary>Whether the recorder is recording.</summary>
internal enum RecordingState
{
    /// <summary>Not recording: no file takes video, though one may still be taking its last audio or being finalized.</summary>
    Stopped,

    /// <summary>Writing the streams to files.</summary>
    Recording,

    /// <summary>Still writing, but the streams show the PAUSED card and the audio is silence: the pause keeps its length in the files.</summary>
    Paused,
}

/// <summary>How the recording is doing, for the console's status line and the viewers' state messages.</summary>
/// <param name="State">Whether it is recording.</param>
/// <param name="Files">The files being written now, one per stream, as full paths; empty when stopped.</param>
/// <param name="Duration">How long the recording is, pauses included, in ticks (100 ns); 0 when stopped.</param>
/// <param name="Bytes">The video written by the recording in progress, or by the last one, in bytes; the audio is not counted.</param>
/// <param name="Problem">Why the last recording stopped by itself (a write error, too little space); null until then, and again once a new one starts.</param>
/// <param name="PauseReason">Why it is paused; null unless it is.</param>
internal readonly record struct RecordingStatus(RecordingState State, IReadOnlyList<string> Files, long Duration, long Bytes, string? Problem, PauseReason? PauseReason = null);

/// <summary>A file this recorder has written, or is writing.</summary>
/// <param name="Id">Identifies it among the files of this run of the program: 1 for the first.</param>
/// <param name="Finished">Whether it is complete: its video has ended and it has been finalized.</param>
/// <param name="MovedTo">Where it was moved to off this PC (--copy-to), so that it is no longer at <paramref name="Path"/>; null if it was not. The recorder never sets it: the capture session adds it (<see cref="RecordingOffload"/>).</param>
internal sealed record RecordedFile(int Id, string Path, DateTimeOffset Started, bool Finished, MovedFile? MovedTo = null);

/// <summary>
/// Records the encoded streams to MP4 files: one file per video stream, each with the audio
/// (see <see cref="FragmentedMp4Writer"/> and <see cref="Mp4FileWriter"/> for what goes into a file, <see cref="RecordingNames"/> for
/// what the files are called).
/// <para>
/// Recording can be started, paused, resumed and stopped at any time; the commands apply to all
/// streams together. Each start makes new files. A change of the streams while recording only
/// touches the streams that changed (see <see cref="SetSources"/>): switching a camera on, off or
/// to another one leaves the screens' and the other cameras' files alone. A pause, which has a
/// reason, keeps its length in the files: the recorder writes on, while the streams show the PAUSED
/// card and the audio is silence (see <see cref="PauseTimeline"/>). With a segment length set, a new file is
/// started on a key frame every N seconds. (A file in the usual MP4 layout is only playable once it
/// has been finalized, so there segments are what limits the cost of a crash; a fragmented MP4
/// file plays up to its last fragment.)
/// </para>
/// <para>
/// Audio reaches the recorder a little later than the video it belongs with (the mixer waits for
/// the slowest device). So a file whose video has ended (a new segment or part, a change of
/// streams, a stop) stays open for audio until the audio has caught up with its end;
/// <see cref="WantsAudio"/> keeps the audio coming until then. When the program stops,
/// <see cref="EndAt"/> ends every file where the stop was asked for, however long the streams take
/// to stop after it.
/// Each frame of audio is placed by its capture time: where the mixer skipped ahead after a stall,
/// the gap is filled with silence, so the audio never drifts away from the video.
/// </para>
/// <para>
/// Threads: video arrives on each stream's encoder thread, audio on the mixer thread, and commands
/// on the session's threads; <c>_lock</c> serializes them all. Files are finalized in the
/// background, off the encoder threads, since that flushes the AAC encoder and writes the index.
/// </para>
/// </summary>
internal sealed class Mp4Recorder : IDisposable
{
    // Audio within half a frame of where a file's audio ends counts as following straight on.
    private const long AudioTolerance = PcmFormat.FrameDuration / 2;

    private static readonly TimeSpan TimerInterval = TimeSpan.FromMilliseconds(250);

    private readonly object _lock = new();
    private readonly RecordingNames _names;
    private readonly long? _segmentLength;
    private readonly int _audioChannels; // the files' audio channels: 1, 2 when split, or 0 for no audio
    private readonly RecordingFileFactory _createFile;
    private readonly Func<string, string, RecordingJournal> _createJournal;
    private readonly Func<string, bool> _exists;
    private readonly List<Task> _finalizing = [];
    private readonly Func<string, long?> _freeSpace;
    private readonly Action<string> _createFolder;
    private readonly List<Closing> _closing = [];
    private readonly List<RecordedFile> _written = [];
    private readonly Timer _timer;
    private long _nextFreeSpaceCheck;
    private int _lastFileId;

    private IReadOnlyList<EncodedStream> _sources = [];
    private List<Track> _tracks = [];
    private readonly Dictionary<string, Track> _departed = []; // by stream id: streams that left this recording, and may come back to it
    private string? _recordingPath; // the name of the recording in progress (RecordingNames.ForRecording)
    private readonly PauseTimeline _pauses;
    private RecordingState _state = RecordingState.Stopped;
    private int _recordingCount;
    private long _recordingBytes;
    private string? _problem;
    private long? _endsAt; // session time: nothing captured from then on is written (EndAt)
    private bool _disposed;

    /// <summary>Sets up a recorder that is not recording yet, and starts its timer, which checks the free space and closes files whose audio has caught up.</summary>
    /// <param name="directory">The folder recordings go to; it is created when a recording starts.</param>
    /// <param name="outputPath">File to record to (relative to <paramref name="directory"/> unless it is a full path), or null for capture-&lt;date&gt;-&lt;time&gt;.mp4.</param>
    /// <param name="segmentLength">Starts a new file, on a key frame, after this much video (--segment); null for one file per stream.</param>
    /// <param name="overwrite">Whether a file of the same name is replaced (--overwrite); otherwise the new name gets a number.</param>
    /// <param name="hasAudio">Whether the files get an audio track.</param>
    /// <param name="createFile">Creates each file: <see cref="FragmentedMp4Writer.Create"/> or <see cref="Mp4FileWriter.Create"/> as <paramref name="format"/> says, unless a test puts a stand-in here.</param>
    /// <param name="exists">Whether a file of that name exists already: <see cref="File.Exists"/>, unless a test says otherwise.</param>
    /// <param name="freeSpace">The free space where the files go, or null if unknown: <see cref="Win32.FreeSpace"/>, unless a test says otherwise.</param>
    /// <param name="createFolder">Creates the folder the files go to, or throws: <see cref="Directory.CreateDirectory(string)"/>, unless a test says otherwise.</param>
    /// <param name="format">How the MP4 files are laid out; a <paramref name="createFile"/> given in its place decides for itself.</param>
    /// <param name="pauses">Where the pauses are kept for the video pipelines and the audio mixer to follow; a timeline of its own if none.</param>
    /// <param name="createJournal">Makes a file's event log from its path and stream id: one beside the file, unless a test keeps them.</param>
    /// <param name="audioChannels">With <paramref name="hasAudio"/>, whether the files' audio is mono or split into two channels, as the mixer's frames have it (<see cref="AudioFrame.Recorded"/>).</param>
    /// <param name="encryptTo">
    /// The certificate the files and their event logs are encrypted to (--encrypt-to), which are
    /// then named name.mp4.enc and name.events.json.enc; null to write them as they are. Only with
    /// <see cref="ContainerFormat.Fmp4"/>. The caller keeps it, and disposes of it after the recorder.
    /// </param>
    public Mp4Recorder(
        string directory,
        string? outputPath,
        TimeSpan? segmentLength,
        bool overwrite,
        bool hasAudio,
        RecordingFileFactory? createFile = null,
        Func<string, bool>? exists = null,
        Func<string, long?>? freeSpace = null,
        Action<string>? createFolder = null,
        ContainerFormat format = ContainerFormat.Fmp4,
        PauseTimeline? pauses = null,
        Func<string, string, RecordingJournal>? createJournal = null,
        AudioChannels audioChannels = AudioChannels.Mono,
        EncryptionRecipient? encryptTo = null)
    {
        if (encryptTo is not null && format != ContainerFormat.Fmp4)
        {
            throw new ArgumentException("Only fragmented MP4 files can be encrypted.", nameof(encryptTo));
        }

        _createJournal = createJournal ?? ((file, stream) => new RecordingJournal(file, stream, DateTimeOffset.Now, encryptTo: encryptTo));
        _pauses = pauses ?? new PauseTimeline(new MediaClock());
        _names = new RecordingNames(directory, outputPath, segmentLength is not null, overwrite, encrypted: encryptTo is not null);
        _segmentLength = segmentLength?.Ticks;
        _audioChannels = hasAudio ? audioChannels.Count() : 0;
        _createFile = createFile ?? (format == ContainerFormat.Fmp4
            ? (path, video, sequenceHeader, channels) => FragmentedMp4Writer.Create(path, video, sequenceHeader, channels, encryptTo)
            : (path, video, sequenceHeader, channels) => Mp4FileWriter.Create(path, video, sequenceHeader, channels));
        _exists = exists ?? File.Exists;
        _freeSpace = freeSpace ?? Win32.FreeSpace;
        _createFolder = createFolder ?? (folder => Directory.CreateDirectory(folder));
        _timer = new Timer(_ => OnTimer(), null, TimerInterval, TimerInterval);
    }

    /// <summary>The folder the recording files are written to.</summary>
    public string Folder => _names.Folder;

    /// <summary>Whether a file in the folder is named as this recorder names its files (<see cref="RecordingNames.Makes"/>).</summary>
    public bool IsRecordingFile(string path) => _names.Makes(path);

    /// <summary>
    /// What recording streams encoded at these bit rates costs, for the log: the most it writes an
    /// hour (each file's video, and its audio track), and a warning when the folder has less than
    /// an hour's worth of space, or null.
    /// </summary>
    public (string Rate, string? Warning) DescribeCost(IEnumerable<int> videoBitrates)
    {
        long perSecond = videoBitrates.Sum(bitrate => bitrate / 8L + (_audioChannels > 0 ? AacEncoder.BytesPerSecond(_audioChannels) : 0));
        long perHour = perSecond * 3600;
        string rate = $"Recording writes up to {Gigabytes(perHour)} an hour ({perSecond * 8 / 1000} kbit/s); a still screen takes far less.";
        // Recording stops when only FreeSpaceReserve is left.
        string? warning = perSecond > 0 && _freeSpace(Folder) is { } free && free - FreeSpaceReserve < perHour
            ? $"Only {Gigabytes(free)} is free in {Folder}: about {Math.Max(0, free - FreeSpaceReserve) / perSecond / 60} minutes of recording before it stops for lack of space."
            : null;
        return (rate, warning);
    }

    private static string Gigabytes(long bytes) => $"{bytes / 1_073_741_824.0:0.0} GB";

    /// <summary>
    /// How long a file that has ended waits for its audio before it is finished without it (the
    /// audio stopped coming: the mixer failed).
    /// </summary>
    internal TimeSpan AudioGrace { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The free space recording leaves alone: it will not start with less, and stops when there is
    /// less, while finalizing the files (which writes their index) still has room. A file in the
    /// usual MP4 layout that runs out of space before it is finalized cannot be played at all.
    /// </summary>
    internal long FreeSpaceReserve { get; init; } = 500L * 1024 * 1024;

    /// <summary>How often the free space is looked at while recording.</summary>
    internal TimeSpan FreeSpaceCheckInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Raised after the recording state or its files change, including when a write error stops the recording.</summary>
    public event Action? StateChanged;

    /// <summary>
    /// Raised once a file is complete, with its path: the file has been finalized and its event log
    /// written for the last time, with the file's size and SHA-256 (<see cref="RecordingJournal.Finish"/>),
    /// so that neither changes again. It is raised on a background thread, after the file is marked
    /// finished in <see cref="GetFiles"/>, and before <see cref="Dispose"/> returns.
    /// </summary>
    public event Action<string>? FileFinished;

    /// <summary>Whether it is recording now. Threads: any.</summary>
    public RecordingState State
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    /// <summary>True while video is being written (or is about to be, waiting for a key frame), paused or not.</summary>
    public bool WantsMedia => State != RecordingState.Stopped;

    /// <summary>
    /// True while audio is wanted: while recording, paused or not, and for a moment after a file
    /// ends, until the audio captured before its end has arrived.
    /// </summary>
    public bool WantsAudio
    {
        get
        {
            lock (_lock)
            {
                return _audioChannels > 0 && (_state != RecordingState.Stopped || _closing.Count > 0);
            }
        }
    }

    /// <summary>How the recording is doing now. Threads: any.</summary>
    public RecordingStatus GetStatus()
    {
        lock (_lock)
        {
            if (_state == RecordingState.Stopped)
            {
                return new RecordingStatus(RecordingState.Stopped, [], 0, _recordingBytes, _problem);
            }

            string[] files = [.. _tracks.Select(track => track.Segment?.File.Path ?? _names.ForFile(track.StreamPath, Math.Max(1, track.FileCount)))];
            long duration = DurationLocked();
            return new RecordingStatus(_state, files, duration, _recordingBytes, _problem, _state == RecordingState.Paused ? _pauses.Current : null);
        }
    }

    /// <summary>
    /// How long the recording is, pauses included: across all its files, as the bytes are, so that
    /// a new segment, part or change of streams does not start the count again. That is the
    /// longest any stream has run, counting each from where the recording was when it joined.
    /// </summary>
    private long DurationLocked() =>
        Math.Max(
            _tracks.Select(track => track.FinishedDuration + (track.Segment?.File.Duration ?? 0)).DefaultIfEmpty().Max(),
            _departed.Values.Select(track => track.FinishedDuration).DefaultIfEmpty().Max());

    /// <summary>
    /// The files this recorder has written or is writing, oldest first: only these, never anything
    /// else in the folder. A name used again (--overwrite) counts as its latest file.
    /// </summary>
    public IReadOnlyList<RecordedFile> GetFiles()
    {
        lock (_lock)
        {
            return [.. _written];
        }
    }

    /// <summary>
    /// Sets the video streams to record. A recording in progress carries on, matching the streams
    /// by id:
    /// <list type="bullet">
    /// <item>a stream that is still there keeps its file;</item>
    /// <item>one put in place of a stream with the same id (another camera, a screen set up again)
    /// continues in that stream's next file (take-camera-part2.mp4), from its first key frame;</item>
    /// <item>a stream new to the recording gets files of its own within it (take-camera.mp4);</item>
    /// <item>the file of a stream that went is finished. Should it come back, it carries on in its
    /// next file.</item>
    /// </list>
    /// </summary>
    public void SetSources(IReadOnlyList<EncodedStream> sources)
    {
        List<EncodedStream> starting;
        lock (_lock)
        {
            _sources = sources;
            if (_state == RecordingState.Stopped)
            {
                return;
            }

            starting = ChangeTracksLocked(sources);
        }

        RequestKeyFrames(starting);
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Starts a new recording (new files), or resumes a paused one. Throws <see cref="RefusedException"/>
    /// if the files may not be created, or there is too little space for them.
    /// </summary>
    public void Start()
    {
        bool folderChecked = false;
        string? lowOnSpace = null;
        while (true)
        {
            // Asked outside the lock: either can be slow on a network share.
            if (!folderChecked && State == RecordingState.Stopped)
            {
                CreateFolder();
                lowOnSpace = LowOnSpace();
                folderChecked = true;
            }

            IReadOnlyList<EncodedStream> sources = [];
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_state == RecordingState.Stopped && !folderChecked)
                {
                    continue; // stopped since it was asked (a write error, too little space): check the folder first
                }

                switch (_state)
                {
                    case RecordingState.Recording:
                        return;
                    case RecordingState.Paused:
                        ResumeLocked();
                        break;
                    default:
                        sources = _sources;
                        if (lowOnSpace is not null)
                        {
                            throw new RefusedException($"{lowOnSpace} Recording needs at least {FreeSpaceReserve / 1_048_576} MB. Free some space or choose another --output-dir.");
                        }

                        _recordingPath = NextRecordingPathLocked();
                        _tracks = [.. _sources.Select(source => new Track(source, RecordingNames.ForStream(_recordingPath, source.Id, several: _sources.Count > 1)))];
                        _recordingBytes = 0;
                        _problem = null;
                        _state = RecordingState.Recording;
                        _nextFreeSpaceCheck = Stopwatch.GetTimestamp() + SecondsToTimestamp(FreeSpaceCheckInterval);
                        break;
                }
            }

            RequestKeyFrames(sources); // the new files' first frames
            StateChanged?.Invoke();
            return;
        }
    }

    /// <summary>
    /// For the program's shutdown: nothing captured at or after <paramref name="time"/> (session
    /// time) goes into the files, while what was captured before it still does as it arrives (the
    /// pictures the encoders have yet to finish, the audio the mixer has yet to hand on), until
    /// <see cref="Dispose"/> finishes them. The streams stop one after another, and each takes a
    /// while (its encoder finishes the pictures it was given), so without this the sound, and the
    /// streams that stop later, would run on past the moment the program was told to stop. An audio
    /// frame that begins before that moment is written whole (it runs past it by less than a
    /// frame). A later call cannot move the end later. Threads: any.
    /// </summary>
    public void EndAt(long time)
    {
        lock (_lock)
        {
            _endsAt = Math.Min(_endsAt ?? long.MaxValue, time);
        }
    }

    /// <summary>Ends the recording and finalizes its files.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            if (_state == RecordingState.Stopped)
            {
                return;
            }

            StopLocked(waitForAudio: true); // the files take the audio that is still to come
        }

        StateChanged?.Invoke();
    }

    /// <summary>
    /// Pauses the recording, for <paramref name="reason"/>: from now until it is resumed or
    /// stopped, the files go on, with the PAUSED card for a picture and silence for sound. Paused
    /// already, it takes the new reason from now on.
    /// </summary>
    public void Pause(PauseReason reason = PauseReason.Manual)
    {
        lock (_lock)
        {
            switch (_state)
            {
                case RecordingState.Paused when _pauses.Current == reason:
                    return;
                case RecordingState.Stopped:
                    throw new RefusedException("Recording is stopped, so there is nothing to pause.");
            }

            _state = RecordingState.Paused;
            _pauses.Begin(reason);
            NoteLocked(new RecordingEvent(0, default, "pause", $"paused for {reason.Label()}") { Reason = reason });
            Log.Info($"Recording paused ({reason.Label()}).");
        }

        StateChanged?.Invoke();
    }

    /// <summary>Ends the pause: the files show what is captured again.</summary>
    public void Resume()
    {
        lock (_lock)
        {
            switch (_state)
            {
                case RecordingState.Recording:
                    return;
                case RecordingState.Stopped:
                    throw new RefusedException("Recording is stopped. Start it instead of resuming.");
            }

            ResumeLocked();
        }

        StateChanged?.Invoke();
    }

    /// <summary>
    /// Adds a frame of the stream <paramref name="sourceId"/> to its file, by its capture time; ignored
    /// unless recording, and until the stream's first key frame, and captured before the end set by
    /// <see cref="EndAt"/>. A key frame may start the stream's next file (a new segment, or a
    /// stream that changed). Called on the stream's encoder thread. A write that fails stops the
    /// recording (<see cref="RecordingStatus.Problem"/>) and raises <see cref="StateChanged"/>,
    /// rather than throwing.
    /// </summary>
    public void WriteVideo(string sourceId, EncodedVideoFrame frame)
    {
        bool failed = false;
        lock (_lock)
        {
            if (_state == RecordingState.Stopped || AfterTheEndLocked(frame.Timestamp) || _tracks.Find(t => t.Source.Id == sourceId) is not { } track)
            {
                return;
            }

            try
            {
                if (frame.IsKeyFrame && frame.SequenceHeader is not null
                    && (track.Segment is null || ShouldStartNewFile(track, track.Segment, frame)))
                {
                    StartNextFileLocked(track, frame);
                }

                if (track.Segment is not { } segment)
                {
                    return; // a file has to begin with a key frame
                }

                long time = segment.FileTime(frame.Timestamp);
                if (_segmentLength is { } length && !track.SegmentKeyFrameRequested && time + frame.Duration >= length)
                {
                    // Asked for ahead of time, so that the next file can start on time.
                    track.SegmentKeyFrameRequested = true;
                    track.Source.RequestKeyFrame();
                }

                segment.File.WriteVideo(frame.Data, time, frame.Duration, frame.IsKeyFrame);
                _recordingBytes += frame.Data.Length;
            }
            catch (Exception ex)
            {
                FailLocked(ex);
                failed = true;
            }
        }

        if (failed)
        {
            StateChanged?.Invoke();
        }
    }

    /// <summary>
    /// Adds a frame of the recordings' audio (<see cref="AudioFrame.Recorded"/>) to every file, by
    /// its capture time; one captured at or after the end set by <see cref="EndAt"/> goes nowhere.
    /// </summary>
    public void WriteAudio(AudioFrame frame)
    {
        bool failed = false;
        lock (_lock)
        {
            if (_audioChannels == 0)
            {
                return;
            }

            if (frame.RecordedChannels != _audioChannels)
            {
                throw new ArgumentException($"The recordings have {_audioChannels} audio channels; the frame has {frame.RecordedChannels}.", nameof(frame));
            }

            try
            {
                // A file whose video has ended takes audio up to its own end, which comes before this one.
                WriteClosingAudioLocked(frame);
                if (AfterTheEndLocked(frame.Timestamp))
                {
                    return;
                }

                foreach (Track track in _tracks)
                {
                    if (track.Segment is { } segment)
                    {
                        WriteAudioLocked(segment, frame);
                    }
                }
            }
            catch (Exception ex)
            {
                FailLocked(ex);
                failed = true;
            }
        }

        if (failed)
        {
            StateChanged?.Invoke();
        }
    }

    /// <summary>Finalizes the open files and waits for every file still being finalized.</summary>
    public void Dispose()
    {
        _timer.Dispose();
        Task[] pending;
        lock (_lock)
        {
            _disposed = true;
            StopLocked(waitForAudio: false);
            pending = [.. _finalizing];
            _finalizing.Clear();
        }

        Task.WaitAll(pending);
    }

    /// <summary>Whether something captured at <paramref name="timestamp"/> comes at or after the end set by <see cref="EndAt"/>.</summary>
    private bool AfterTheEndLocked(long timestamp) => _endsAt is { } end && timestamp >= end;

    private static void RequestKeyFrames(IEnumerable<EncodedStream> sources)
    {
        // A file has to begin with a key frame; ask for one rather than wait for the next scheduled one.
        foreach (EncodedStream source in sources)
        {
            source.RequestKeyFrame();
        }
    }

    /// <summary>Matches the recording's tracks to a new set of streams (see <see cref="SetSources"/>); returns the streams that are to start a file.</summary>
    private List<EncodedStream> ChangeTracksLocked(IReadOnlyList<EncodedStream> sources)
    {
        long duration = DurationLocked();
        var tracks = new List<Track>();
        var starting = new List<EncodedStream>();
        foreach (EncodedStream source in sources)
        {
            Track? track = _tracks.Find(track => track.Source.Id == source.Id);
            if (track?.Source == source)
            {
                tracks.Add(track);
                continue;
            }

            if (track is not null)
            {
                EndFileLocked(track); // another stream with the same id: its next file
            }
            else if (!_departed.Remove(source.Id, out track))
            {
                track = new Track(source, RecordingNames.ForStream(_recordingPath!, source.Id, several: true));
                Log.Info($"Recording {source.Id} as well, from its next key frame.");
            }

            track.Source = source;
            track.FinishedDuration = duration; // its time counts on from the recording's
            tracks.Add(track);
            starting.Add(source);
        }

        foreach (Track track in _tracks.Except(tracks))
        {
            EndFileLocked(track);
            _departed[track.Source.Id] = track;
        }

        _tracks = tracks;
        return starting;
    }

    /// <summary>
    /// Detaches the track's file, if it has one, and finishes it: once the audio captured before
    /// its video ended (<paramref name="endsAt"/>, session time; by default where its last frame
    /// ends) has arrived, or straight away without <paramref name="waitForAudio"/>. The track's next
    /// file starts at a key frame. Detached first, so that a failure after this (creating the next
    /// file, say) cannot finish it a second time.
    /// </summary>
    private void EndFileLocked(Track track, long? endsAt = null, bool waitForAudio = true)
    {
        track.SegmentKeyFrameRequested = false;
        if (track.Segment is not { } segment)
        {
            return;
        }

        track.Segment = null;
        track.FinishedDuration += segment.File.Duration;
        if (waitForAudio)
        {
            FinishAfterItsAudioLocked(segment, endsAt ?? segment.SessionTime(segment.File.Duration));
        }
        else
        {
            FinishLaterLocked(segment);
        }
    }

    /// <summary>Ends the recording, and a pause with it: its files are finished, once their audio has arrived (<paramref name="waitForAudio"/>), or straight away.</summary>
    private void StopLocked(bool waitForAudio)
    {
        if (_state == RecordingState.Paused)
        {
            _pauses.End(); // the streams show the picture again, recorded or not
        }

        _state = RecordingState.Stopped;
        FinishFilesLocked(waitForAudio);
        _tracks = [];
        _departed.Clear();
        _recordingPath = null;
    }

    /// <summary>
    /// Settles the name of a new recording. A recording only counts once its name is settled, so
    /// that a refused start (the name is taken) does not move later recordings on to the next number.
    /// </summary>
    private string NextRecordingPathLocked()
    {
        string path = _names.ForRecording(_recordingCount + 1, [.. _sources.Select(source => source.Id)], DateTime.Now, _exists);
        _recordingCount++;
        return path;
    }

    private void ResumeLocked()
    {
        _state = RecordingState.Recording;
        _pauses.End();
        NoteLocked(new RecordingEvent(0, default, "resume", "resumed"));
        Log.Info("Recording resumed.");
    }

    private bool ShouldStartNewFile(Track track, Segment segment, EncodedVideoFrame keyFrame)
    {
        // A different SPS/PPS means a different encoder configuration (a new frame rate, or a fall
        // back from hardware to software); one MP4 video track cannot hold both.
        if (!keyFrame.SequenceHeader.AsSpan().SequenceEqual(segment.SequenceHeader))
        {
            return true;
        }

        // The key frame asked for at the end of a segment starts the next one, even if it lands a
        // little short of the length (frame times are when each frame was captured, not exact
        // multiples of the frame duration); otherwise the segment would run on to the next
        // scheduled key frame.
        return _segmentLength is { } length && (track.SegmentKeyFrameRequested || segment.FileTime(keyFrame.Timestamp) >= length);
    }

    /// <summary>Finishes the track's file, if it has one, and starts its next file with this key frame.</summary>
    private void StartNextFileLocked(Track track, EncodedVideoFrame keyFrame)
    {
        EndFileLocked(track, endsAt: keyFrame.Timestamp); // the old file's video ends where the new one's begins
        (string path, track.FileCount) = _names.NextFile(track.StreamPath, track.FileCount, _exists);
        IRecordingFile file = _createFile(path, track.Source.Config, keyFrame.SequenceHeader!, _audioChannels);
        RecordingJournal journal = _createJournal(path, track.Source.Id);
        var segment = new Segment(++_lastFileId, file, journal, keyFrame.Timestamp, keyFrame.SequenceHeader!);
        track.Segment = segment;
        _written.RemoveAll(written => written.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        _written.Add(new RecordedFile(segment.Id, path, DateTimeOffset.Now, Finished: false));
        Log.Info($"Recording to {path}");

        // The log says how the file began, and that it began paused if it did.
        journal.Add(new RecordingEvent(0, DateTimeOffset.Now, "begin", track.FileCount == 1 ? "the recording began" : "the recording went on in this file"));
        if (_state == RecordingState.Paused && _pauses.Current is { } reason)
        {
            journal.Add(new RecordingEvent(0, DateTimeOffset.Now, "pause", $"paused for {reason.Label()}") { Reason = reason });
        }

        foreach (RecordingEvent inForce in InForce?.Invoke() ?? [])
        {
            journal.Add(inForce with { Time = 0, At = DateTimeOffset.Now });
        }
    }

    /// <summary>
    /// What is kept out of the capture when a file begins (redactions, things paused on their
    /// own), for its event log to start with; set by the capture session.
    /// </summary>
    public Func<IEnumerable<RecordingEvent>>? InForce { get; set; }

    /// <summary>
    /// Writes <paramref name="event"/> in the event log of every file being recorded, at the time
    /// it is now on each one's timeline (its own <see cref="RecordingEvent.Time"/> and
    /// <see cref="RecordingEvent.At"/> are replaced), with who asked (<see cref="RequestContext"/>)
    /// unless it says. Nothing is written while the recording is stopped.
    /// </summary>
    public void Note(RecordingEvent @event)
    {
        lock (_lock)
        {
            NoteLocked(@event);
        }
    }

    /// <summary>
    /// Puts a marker in the recording now, with a <paramref name="label"/> for people ("complaint"),
    /// in every file's event log. Throws <see cref="RefusedException"/> while it is stopped.
    /// </summary>
    public void Mark(string? label)
    {
        lock (_lock)
        {
            if (_state == RecordingState.Stopped)
            {
                throw new RefusedException("Recording is stopped, so there is nothing to mark.");
            }

            NoteLocked(new RecordingEvent(0, default, "marker", label is null ? "a marker" : $"a marker: {label}") { Label = label });
            Log.Info(label is null ? "Marker put in the recording." : $"Marker put in the recording: {label}");
        }
    }

    private void NoteLocked(RecordingEvent @event)
    {
        long now = _pauses.Clock.Now;
        DateTimeOffset at = DateTimeOffset.Now;
        string? from = @event.From ?? RequestContext.From;
        string? person = @event.From is null ? RequestContext.Person : @event.Person;
        foreach (Track track in _tracks)
        {
            if (track.Segment is { } segment)
            {
                double time = Math.Max(0, segment.FileTime(now)) / (double)MediaClock.TicksPerSecond;
                segment.Journal.Add(@event with { Time = Math.Round(time, 3), At = at, From = from, Person = person });
            }
        }
    }

    /// <summary>
    /// Puts a frame of audio into a file at the place its capture time gives it. The file's audio
    /// is one continuous run of samples, so the frame has to follow on from what is there: where
    /// it would leave a gap (the mixer skipped ahead after a stall), the gap is filled with
    /// silence first; audio the file already has is left out.
    /// </summary>
    private static void WriteAudioLocked(Segment segment, AudioFrame frame)
    {
        long time = segment.FileTime(frame.Timestamp);
        if (time < 0)
        {
            return; // captured before this file's first video frame
        }

        long gap = time - segment.File.AudioEnd;
        if (gap < -AudioTolerance)
        {
            return;
        }

        if (gap > AudioTolerance)
        {
            segment.File.PadAudioTo(time);
        }

        segment.File.WriteAudio(time, MemoryMarshal.AsBytes(frame.Recorded.AsSpan()));
    }

    /// <summary>Gives the files whose video has ended the audio captured before their end, and finishes those the audio has caught up with.</summary>
    private void WriteClosingAudioLocked(AudioFrame frame)
    {
        for (int i = 0; i < _closing.Count; i++)
        {
            Closing closing = _closing[i];
            if (frame.Timestamp < closing.EndsAt)
            {
                WriteAudioLocked(closing.Segment, frame);
                continue;
            }

            _closing.RemoveAt(i--);
            FinishLaterLocked(closing.Segment);
        }
    }

    /// <summary>
    /// Detaches every open file from its track and finishes it, once the audio captured before its
    /// video ended has arrived (<paramref name="waitForAudio"/>), or straight away.
    /// </summary>
    private void FinishFilesLocked(bool waitForAudio)
    {
        foreach (Track track in _tracks)
        {
            EndFileLocked(track, waitForAudio: waitForAudio);
        }

        if (!waitForAudio)
        {
            foreach (Closing closing in _closing)
            {
                FinishLaterLocked(closing.Segment);
            }

            _closing.Clear();
        }
    }

    /// <summary>Finishes a file whose video ended at <paramref name="endsAt"/> (session time) once its audio has caught up.</summary>
    private void FinishAfterItsAudioLocked(Segment segment, long endsAt)
    {
        if (_audioChannels > 0)
        {
            _closing.Add(new Closing(segment, endsAt, DeadlineLocked()));
        }
        else
        {
            FinishLaterLocked(segment);
        }
    }

    private static long SecondsToTimestamp(TimeSpan span) => (long)(span.TotalSeconds * Stopwatch.Frequency);

    private long DeadlineLocked() => Stopwatch.GetTimestamp() + SecondsToTimestamp(AudioGrace);

    private void OnTimer()
    {
        GiveUpOnLateAudio();
        CheckFreeSpace();
    }

    /// <summary>Makes sure the folder exists, so that a recording that cannot be written there is refused with the reason, not stopped at its first frame.</summary>
    private void CreateFolder()
    {
        try
        {
            _createFolder(Folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new RefusedException($"Recordings cannot be saved in {Folder}: {ex.Message} Choose another --output-dir.", ex);
        }
    }

    /// <summary>Null when there is room enough (or nobody can tell); otherwise how little there is.</summary>
    private string? LowOnSpace()
    {
        long? free = _freeSpace(Folder);
        return free < FreeSpaceReserve ? $"Only {free / 1_048_576} MB is free in {Folder}." : null;
    }

    /// <summary>Every few seconds while recording: stops in time to finalize the files when space runs low.</summary>
    private void CheckFreeSpace()
    {
        lock (_lock)
        {
            if (_disposed || _state == RecordingState.Stopped || Stopwatch.GetTimestamp() < _nextFreeSpaceCheck)
            {
                return;
            }

            _nextFreeSpaceCheck = Stopwatch.GetTimestamp() + SecondsToTimestamp(FreeSpaceCheckInterval);
        }

        if (LowOnSpace() is not { } problem)
        {
            return;
        }

        lock (_lock)
        {
            if (_disposed || _state == RecordingState.Stopped)
            {
                return;
            }

            Log.Error($"Recording stopped: {problem} It stops below {FreeSpaceReserve / 1_048_576} MB, so that the files can still be finalized.");
            _problem = $"{problem} Recording stops below {FreeSpaceReserve / 1_048_576} MB.";
            StopLocked(waitForAudio: false);
        }

        StateChanged?.Invoke();
    }

    /// <summary>Goes on without audio that is overdue: its files are finished.</summary>
    private void GiveUpOnLateAudio()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            long now = Stopwatch.GetTimestamp();
            for (int i = 0; i < _closing.Count; i++)
            {
                if (_closing[i].Deadline <= now)
                {
                    Log.Debug($"No more audio arrived for {_closing[i].Segment.File.Path}; finishing it without.");
                    FinishLaterLocked(_closing[i].Segment);
                    _closing.RemoveAt(i--);
                }
            }
        }
    }

    /// <summary>
    /// Finishes the file in the background, then its event log (its length, size and SHA-256), and
    /// then says so (<see cref="FileFinished"/>).
    /// </summary>
    private void FinishLaterLocked(Segment segment)
    {
        _finalizing.RemoveAll(task => task.IsCompleted);
        _finalizing.Add(Task.Run(() =>
        {
            try
            {
                segment.File.Finish();
                segment.Journal.Finish(segment.File.Duration / (double)MediaClock.TicksPerSecond);
            }
            finally
            {
                MarkFinished(segment.Id);
            }

            FileFinished?.Invoke(segment.File.Path);
        }));
    }

    /// <summary>Marks the file as complete in <see cref="GetFiles"/>, finalized or not (if that failed, it is as complete as it gets).</summary>
    private void MarkFinished(int id)
    {
        lock (_lock)
        {
            if (_written.FindIndex(written => written.Id == id) is var index and >= 0)
            {
                _written[index] = _written[index] with { Finished = true };
            }
        }
    }

    /// <summary>Stops recording after a write error (for example a full disk) without stopping the capture.</summary>
    private void FailLocked(Exception exception)
    {
        Log.Error($"Recording stopped: {exception.Message}");
        _problem = exception.Message;
        StopLocked(waitForAudio: false);
    }

    /// <summary>The recording of one video stream: its current file, and how far it has got.</summary>
    /// <param name="streamPath">The name of the stream's files, before numbering (see <see cref="RecordingNames.ForFile"/>).</param>
    private sealed class Track(EncodedStream source, string streamPath)
    {
        /// <summary>The stream now: another one with the same id may take its place.</summary>
        public EncodedStream Source { get; set; } = source;

        /// <summary>The name of the stream's files, before numbering.</summary>
        public string StreamPath { get; } = streamPath;

        /// <summary>The file being written now; null until the stream's first key frame, and between its files.</summary>
        public Segment? Segment { get; set; }

        /// <summary>The number of its last file (see <see cref="RecordingNames.ForFile"/>); 0 before the first.</summary>
        public int FileCount { get; set; }

        /// <summary>
        /// The recording's length up to the end of its last finished file: where the recording was
        /// when the stream joined it, plus its files since then (segments, parts).
        /// </summary>
        public long FinishedDuration { get; set; }

        /// <summary>Whether a key frame has been asked of the stream for its next segment; cleared when that file starts.</summary>
        public bool SegmentKeyFrameRequested { get; set; }
    }

    /// <summary>A file being written for a track, and how its timeline relates to the session clock.</summary>
    /// <param name="id">The file's id in <see cref="GetFiles"/>.</param>
    private sealed class Segment(int id, IRecordingFile file, RecordingJournal journal, long origin, byte[] sequenceHeader)
    {
        /// <summary>The file's id in <see cref="GetFiles"/>.</summary>
        public int Id { get; } = id;

        /// <summary>The file being written.</summary>
        public IRecordingFile File { get; } = file;

        /// <summary>The file's event log.</summary>
        public RecordingJournal Journal { get; } = journal;

        /// <summary>The SPS/PPS the file's video was set up with.</summary>
        public byte[] SequenceHeader { get; } = sequenceHeader;

        /// <summary>Where a session-clock time falls on the file's timeline, which starts at zero at its first video frame.</summary>
        public long FileTime(long sessionTime) => sessionTime - origin;

        /// <summary>The session-clock time of a point on the file's timeline.</summary>
        public long SessionTime(long fileTime) => fileTime + origin;
    }

    /// <summary>A file whose video has ended at <paramref name="EndsAt"/> (session time), waiting for the audio captured before then.</summary>
    /// <param name="Deadline">When to finish it anyway, as a <see cref="Stopwatch"/> timestamp.</param>
    private sealed record Closing(Segment Segment, long EndsAt, long Deadline);
}
