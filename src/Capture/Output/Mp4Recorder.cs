using System.Diagnostics;
using System.Runtime.InteropServices;
using Capture.Audio;
using Capture.Interop;
using Capture.Video;

namespace Capture.Output;

internal enum RecordingState
{
    Stopped,
    Recording,
    Paused,
}

/// <param name="Problem">Why the last recording stopped by itself (a write error, too little space); null until then, and again once a new one starts.</param>
internal readonly record struct RecordingStatus(RecordingState State, IReadOnlyList<string> Files, long Duration, long Bytes, string? Problem);

/// <summary>A file this recorder has written, or is writing.</summary>
/// <param name="Id">Identifies it among the files of this run of the program: 1 for the first.</param>
/// <param name="Finished">Whether it is complete: its video has ended and it has been finalized.</param>
internal sealed record RecordedFile(int Id, string Path, DateTimeOffset Started, bool Finished);

/// <summary>
/// Records the encoded streams to MP4 files: one file per video stream, each with the audio
/// (see <see cref="Mp4FileWriter"/> for what goes into a file, <see cref="RecordingNames"/> for
/// what the files are called).
/// <para>
/// Recording can be started, paused, resumed and stopped at any time; the commands apply to all
/// streams together. Each start makes new files. A change of the streams while recording only
/// touches the streams that changed (see <see cref="SetSources"/>): switching the camera on, off or
/// to another one leaves the screens' files alone. A pause leaves no gap in the files (their
/// timeline simply continues at the resume point). With a segment length set, a new file is
/// started on a key frame every N seconds. (A file in the usual MP4 layout is only playable once it
/// has been finalized, so there segments are what limits the cost of a crash; a fragmented MP4
/// file plays up to its last fragment.)
/// </para>
/// <para>
/// Audio reaches the recorder a little later than the video it belongs with (the mixer waits for
/// the slowest device). So a file whose video has ended (a new segment or part, a change of
/// streams, a stop) stays open for audio until the audio has caught up with its end, and a pause
/// takes the audio captured before it; <see cref="WantsAudio"/> keeps the audio coming until then.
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
    private readonly bool _hasAudio;
    private readonly RecordingFileFactory _createFile;
    private readonly Func<string, bool> _exists;
    private readonly List<Task> _finalizing = [];
    private readonly Func<string, long?> _freeSpace;
    private readonly Action<string> _createFolder;
    private readonly List<Closing> _closing = [];
    private readonly List<RecordedFile> _written = [];
    private readonly Dictionary<IRecordingFile, int> _writtenIds = new(ReferenceEqualityComparer.Instance);
    private readonly Timer _timer;
    private long _nextFreeSpaceCheck;
    private int _lastFileId;

    private IReadOnlyList<EncodedStream> _sources = [];
    private List<Track> _tracks = [];
    private readonly Dictionary<string, Track> _departed = []; // by stream id: streams that left this recording, and may come back to it
    private string? _recordingPath; // the name of the recording in progress (RecordingNames.ForRecording)
    private RecordingState _state = RecordingState.Stopped;
    private PauseTail? _pauseTail;
    private int _recordingCount;
    private long _recordingBytes;
    private string? _problem;
    private bool _disposed;

    /// <param name="directory">The folder recordings go to; it is created when a recording starts.</param>
    /// <param name="outputPath">File to record to (relative to <paramref name="directory"/> unless it is a full path), or null for capture-&lt;date&gt;-&lt;time&gt;.mp4.</param>
    /// <param name="createFile">Creates each file: <see cref="Mp4FileWriter.Create"/>, unless a test puts a stand-in here.</param>
    /// <param name="exists">Whether a file of that name exists already: <see cref="File.Exists"/>, unless a test says otherwise.</param>
    /// <param name="freeSpace">The free space where the files go, or null if unknown: <see cref="Win32.FreeSpace"/>, unless a test says otherwise.</param>
    /// <param name="createFolder">Creates the folder the files go to, or throws: <see cref="Directory.CreateDirectory(string)"/>, unless a test says otherwise.</param>
    /// <param name="format">How the MP4 files are laid out; a <paramref name="createFile"/> given in its place decides for itself.</param>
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
        ContainerFormat format = ContainerFormat.Fmp4)
    {
        _names = new RecordingNames(directory, outputPath, segmentLength is not null, overwrite);
        _segmentLength = segmentLength?.Ticks;
        _hasAudio = hasAudio;
        _createFile = createFile ?? ((path, video, sequenceHeader, withAudio) => Mp4FileWriter.Create(path, video, sequenceHeader, withAudio, format));
        _exists = exists ?? File.Exists;
        _freeSpace = freeSpace ?? Win32.FreeSpace;
        _createFolder = createFolder ?? (folder => Directory.CreateDirectory(folder));
        _timer = new Timer(_ => OnTimer(), null, TimerInterval, TimerInterval);
    }

    /// <summary>The folder the recording files are written to.</summary>
    public string Folder => _names.Folder;

    /// <summary>
    /// What recording streams encoded at these bit rates costs, for the log: the most it writes an
    /// hour (each file's video, and its audio track), and a warning when the folder has less than
    /// an hour's worth of space, or null.
    /// </summary>
    public (string Rate, string? Warning) DescribeCost(IEnumerable<int> videoBitrates)
    {
        long perSecond = videoBitrates.Sum(bitrate => bitrate / 8L + (_hasAudio ? Mp4FileWriter.AacBytesPerSecond : 0));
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
    /// How long a file that has ended waits for its audio, and a pause for the audio captured
    /// before it, before going on without it (the audio stopped coming: the mixer failed).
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

    /// <summary>True while video is being written (or is about to be, waiting for a key frame).</summary>
    public bool WantsMedia => State == RecordingState.Recording;

    /// <summary>
    /// True while audio is wanted: while recording, and for a moment after a file ends or a pause
    /// begins, until the audio captured before that point has arrived.
    /// </summary>
    public bool WantsAudio
    {
        get
        {
            lock (_lock)
            {
                return _hasAudio && (_state == RecordingState.Recording || _closing.Count > 0 || _pauseTail is not null);
            }
        }
    }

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
            return new RecordingStatus(_state, files, duration, _recordingBytes, _problem);
        }
    }

    /// <summary>
    /// How long the recording is, pauses left out: across all its files, as the bytes are, so that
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
        // Asked outside the lock: either can be slow on a network share.
        string? lowOnSpace = null;
        if (State == RecordingState.Stopped)
        {
            CreateFolder();
            lowOnSpace = LowOnSpace();
        }

        IReadOnlyList<EncodedStream> sources;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            switch (_state)
            {
                case RecordingState.Recording:
                    return;
                case RecordingState.Paused:
                    ResumeLocked();
                    break;
                default:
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

            sources = _sources;
        }

        RequestKeyFrames(sources);
        StateChanged?.Invoke();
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

    /// <summary>Suspends writing; the files stay open.</summary>
    public void Pause()
    {
        lock (_lock)
        {
            switch (_state)
            {
                case RecordingState.Paused:
                    return;
                case RecordingState.Stopped:
                    throw new RefusedException("Recording is stopped, so there is nothing to pause.");
            }

            _state = RecordingState.Paused;
            long? until = null;
            foreach (Track track in _tracks)
            {
                if (track.Segment is { } segment)
                {
                    if (!track.ResumePending)
                    {
                        track.PausedAt = segment.SessionTime(segment.File.Duration);
                    }

                    until = Math.Max(until ?? long.MinValue, track.PausedAt);
                }
            }

            // The audio captured before the pause is still on its way.
            _pauseTail = _hasAudio && until is { } end ? new PauseTail(end, DeadlineLocked()) : null;
        }

        StateChanged?.Invoke();
    }

    /// <summary>Continues a paused recording in the same files.</summary>
    public void Resume()
    {
        IReadOnlyList<EncodedStream> sources;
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
            sources = _sources;
        }

        RequestKeyFrames(sources);
        StateChanged?.Invoke();
    }

    public void WriteVideo(string sourceId, EncodedVideoFrame frame)
    {
        bool failed = false;
        lock (_lock)
        {
            if (_state != RecordingState.Recording || _tracks.Find(t => t.Source.Id == sourceId) is not { } track)
            {
                return;
            }

            try
            {
                if (frame.IsKeyFrame && frame.SequenceHeader is not null)
                {
                    if (track.Segment is { } current && track.ResumePending)
                    {
                        // Everything between the pause and this key frame is cut out of the file's timeline.
                        current.PausedTotal += frame.Timestamp - track.PausedAt;
                        current.ResumedAt = frame.Timestamp;
                        track.ResumePending = false;
                    }

                    if (track.Segment is null || ShouldStartNewFile(track, track.Segment, frame))
                    {
                        StartNextFileLocked(track, frame);
                    }
                }

                if (track.Segment is not { } segment || track.ResumePending)
                {
                    return; // a file, and the part after a pause, has to begin with a key frame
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

    public void WriteAudio(AudioFrame frame)
    {
        bool failed = false;
        lock (_lock)
        {
            if (!_hasAudio)
            {
                return;
            }

            try
            {
                WriteClosingAudioLocked(frame);
                if (_pauseTail is { } tail && frame.Timestamp >= tail.Until)
                {
                    _pauseTail = null; // the audio has caught up with the pause
                }

                foreach (Track track in _tracks)
                {
                    WriteAudioLocked(track, frame);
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

    /// <summary>Finishes the track's file, if it has one, once the audio captured before its end has arrived; the track's next file starts at a key frame.</summary>
    private void EndFileLocked(Track track)
    {
        track.ResumePending = false;
        track.SegmentKeyFrameRequested = false;
        if (track.Segment is { } segment)
        {
            track.Segment = null;
            track.FinishedDuration += segment.File.Duration;

            // When paused, that is the pause point: SessionTime does not count the pause yet.
            FinishAfterItsAudioLocked(segment, endsAt: segment.SessionTime(segment.File.Duration));
        }
    }

    /// <summary>Ends the recording: its files are finished, once their audio has arrived (<paramref name="waitForAudio"/>), or straight away.</summary>
    private void StopLocked(bool waitForAudio)
    {
        _state = RecordingState.Stopped;
        _pauseTail = null;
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

        // With a file open, writing picks up again at the next key frame; without one, the file simply starts there.
        foreach (Track track in _tracks)
        {
            track.ResumePending = track.Segment is not null;
        }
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
        if (track.Segment is { } finished)
        {
            // Detached before the next file is created: should creating it fail, FailLocked
            // finishes the track's file, and it must not finish this one a second time.
            track.Segment = null;
            track.FinishedDuration += finished.File.Duration;
            FinishAfterItsAudioLocked(finished, endsAt: keyFrame.Timestamp);
        }

        (string path, track.FileCount) = _names.NextFile(track.StreamPath, track.FileCount, _exists);
        track.SegmentKeyFrameRequested = false;
        IRecordingFile file = _createFile(path, track.Source.Config, keyFrame.SequenceHeader!, _hasAudio);
        track.Segment = new Segment(file, keyFrame.Timestamp, keyFrame.SequenceHeader!);
        _written.RemoveAll(written => written.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        _written.Add(new RecordedFile(++_lastFileId, path, DateTimeOffset.Now, Finished: false));
        _writtenIds[file] = _lastFileId;
        Log.Info($"Recording to {path}");
    }

    private void WriteAudioLocked(Track track, AudioFrame frame)
    {
        if (track.Segment is not { } segment)
        {
            return;
        }

        // Audio reaches the recorder a little later than the video it belongs with, so a frame is
        // judged by when it was captured, not by the state right now: what was captured before a
        // pause began is still written, what was captured during the pause is not.
        bool suspended = _state == RecordingState.Paused || track.ResumePending;
        if (suspended ? frame.Timestamp >= track.PausedAt : frame.Timestamp < segment.ResumedAt)
        {
            return;
        }

        WriteAudioLocked(segment, frame);
    }

    /// <summary>
    /// Puts a frame of audio into a file at the place its capture time gives it. The file's audio
    /// is one continuous run of samples, so the frame has to follow on from what is there: where
    /// it would leave a gap (the mixer skipped ahead after a stall, or a pause was cut out of the
    /// file), the gap is filled with silence first; audio the file already has is left out.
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

        segment.File.WriteAudio(time, MemoryMarshal.AsBytes(frame.Samples.AsSpan()));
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
            FinishLaterLocked(closing.Segment.File);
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
            if (waitForAudio)
            {
                EndFileLocked(track);
            }
            else if (track.Segment is { } segment)
            {
                track.Segment = null;
                FinishLaterLocked(segment.File);
            }
        }

        if (!waitForAudio)
        {
            foreach (Closing closing in _closing)
            {
                FinishLaterLocked(closing.Segment.File);
            }

            _closing.Clear();
        }
    }

    /// <summary>Finishes a file whose video ended at <paramref name="endsAt"/> (session time) once its audio has caught up.</summary>
    private void FinishAfterItsAudioLocked(Segment segment, long endsAt)
    {
        if (_hasAudio)
        {
            _closing.Add(new Closing(segment, endsAt, DeadlineLocked()));
        }
        else
        {
            FinishLaterLocked(segment.File);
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

    /// <summary>Goes on without audio that is overdue: its files are finished, and a pause stops waiting for it.</summary>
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
                    FinishLaterLocked(_closing[i].Segment.File);
                    _closing.RemoveAt(i--);
                }
            }

            if (_pauseTail is { } tail && tail.Deadline <= now)
            {
                _pauseTail = null;
            }
        }
    }

    private void FinishLaterLocked(IRecordingFile file)
    {
        _finalizing.RemoveAll(task => task.IsCompleted);
        _finalizing.Add(Task.Run(() =>
        {
            try
            {
                file.Finish();
            }
            finally
            {
                MarkFinished(file);
            }
        }));
    }

    /// <summary>Marks the file as complete in <see cref="GetFiles"/>, finalized or not (if that failed, it is as complete as it gets).</summary>
    private void MarkFinished(IRecordingFile file)
    {
        lock (_lock)
        {
            if (_writtenIds.Remove(file, out int id) && _written.FindIndex(written => written.Id == id) is var index and >= 0)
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

    /// <summary>The recording of one video stream: its current file and its pause bookkeeping.</summary>
    /// <param name="streamPath">The name of the stream's files, before numbering (see <see cref="RecordingNames.ForFile"/>).</param>
    private sealed class Track(EncodedStream source, string streamPath)
    {
        /// <summary>The stream now: another one with the same id may take its place.</summary>
        public EncodedStream Source { get; set; } = source;

        public string StreamPath { get; } = streamPath;

        public Segment? Segment { get; set; }

        /// <summary>The number of its last file (see <see cref="RecordingNames.ForFile"/>); 0 before the first.</summary>
        public int FileCount { get; set; }

        /// <summary>
        /// The recording's length up to the end of its last finished file: where the recording was
        /// when the stream joined it, plus its files since then (segments, parts).
        /// </summary>
        public long FinishedDuration { get; set; }

        public bool SegmentKeyFrameRequested { get; set; }

        /// <summary>Set by a resume: writing restarts at the next key frame.</summary>
        public bool ResumePending { get; set; }

        /// <summary>Session-clock time at which the last pause began.</summary>
        public long PausedAt { get; set; }
    }

    /// <summary>A file being written for a track, and how its timeline relates to the session clock.</summary>
    private sealed class Segment(IRecordingFile file, long origin, byte[] sequenceHeader)
    {
        public IRecordingFile File { get; } = file;

        /// <summary>The SPS/PPS the file's video was set up with.</summary>
        public byte[] SequenceHeader { get; } = sequenceHeader;

        /// <summary>Total time cut out of this file by pauses.</summary>
        public long PausedTotal { get; set; }

        /// <summary>Session-clock time at which writing last resumed after a pause.</summary>
        public long ResumedAt { get; set; }

        /// <summary>Where a session-clock time falls on the file's timeline, which starts at zero at its first video frame.</summary>
        public long FileTime(long sessionTime) => sessionTime - origin - PausedTotal;

        /// <summary>The session-clock time of a point on the file's timeline.</summary>
        public long SessionTime(long fileTime) => fileTime + origin + PausedTotal;
    }

    /// <summary>A file whose video has ended at <paramref name="EndsAt"/> (session time), waiting for the audio captured before then.</summary>
    /// <param name="Deadline">When to finish it anyway, as a <see cref="Stopwatch"/> timestamp.</param>
    private sealed record Closing(Segment Segment, long EndsAt, long Deadline);

    /// <summary>A pause waiting for the audio captured before it (up to <paramref name="Until"/>, session time).</summary>
    private sealed record PauseTail(long Until, long Deadline);
}
