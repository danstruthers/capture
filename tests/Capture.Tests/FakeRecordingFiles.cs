using Capture.Audio;
using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// Stand-ins for the recorder's files: nothing touches the disk or Media Foundation, and every
/// write is kept, so that a test can see exactly what the recorder put into which file and when.
/// </summary>
internal sealed class FakeRecordingFiles
{
    public const string Folder = @"C:\recordings";

    private readonly object _lock = new();
    private readonly List<FakeRecordingFile> _created = [];
    private long _freeSpace = -1;

    /// <summary>The pauses the recorder keeps, as the streams and the audio would follow them.</summary>
    public PauseTimeline Pauses { get; } = new(new MediaClock());

    /// <summary>Names that exist already, as if left by an earlier run.</summary>
    public HashSet<string> Existing { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Makes creating the folder throw, as for a folder on a drive that is not there.</summary>
    public bool FolderFails { get; set; }

    /// <summary>Makes creating the file of this number (counting from 1, over all streams) throw.</summary>
    public int? FailCreating { get; set; }

    /// <summary>Every file the recorder made, in order.</summary>
    public IReadOnlyList<FakeRecordingFile> Created
    {
        get
        {
            lock (_lock)
            {
                return [.. _created];
            }
        }
    }

    /// <summary>The only file made; fails the test if there is not exactly one.</summary>
    public FakeRecordingFile Single() => Assert.Single(Created);

    /// <summary>The file made with this name (without its folder).</summary>
    public FakeRecordingFile Named(string name) => Created.Single(file => Path.GetFileName(file.Path) == name);

    /// <summary>The free space the recorder is told about; null for "unknown".</summary>
    public long? FreeSpace
    {
        get => Interlocked.Read(ref _freeSpace) is var free && free >= 0 ? free : null;
        set => Interlocked.Exchange(ref _freeSpace, value ?? -1);
    }

    /// <summary>Each file's event log as last written, by the file's path: the recorder writes none to the disk.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, string> Journals { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A recorder that writes to these files. Unless told otherwise it records take.mp4 in
    /// <see cref="Folder"/>, with audio and without segments, and waits up to ten seconds for a file's
    /// last audio (<paramref name="audioGrace"/>); it looks at the free space every 100 ms. Its event
    /// logs go to <see cref="Journals"/>, each finished file 1000 bytes with a SHA-256 of "0123".
    /// </summary>
    public Mp4Recorder NewRecorder(string? output = "take.mp4", TimeSpan? segmentLength = null, bool hasAudio = true, TimeSpan? audioGrace = null, AudioChannels audioChannels = AudioChannels.Mono) =>
        new(Folder, output, segmentLength, overwrite: false, hasAudio, Create, Existing.Contains, _ => FreeSpace, CreateFolder, pauses: Pauses,
            createJournal: (file, stream) => new RecordingJournal(file, stream, DateTimeOffset.Now, json => Journals[file] = json, () => (1000, "0123")), audioChannels: audioChannels)
        {
            AudioGrace = audioGrace ?? TimeSpan.FromSeconds(10), // longer than any test takes, unless it is about this
            FreeSpaceCheckInterval = TimeSpan.FromMilliseconds(100),
        };

    private void CreateFolder(string folder)
    {
        if (FolderFails)
        {
            throw new DirectoryNotFoundException($"Could not find a part of the path '{folder}'.");
        }
    }

    private IRecordingFile Create(string path, H264EncoderConfig video, byte[] sequenceHeader, int audioChannels)
    {
        lock (_lock)
        {
            if (_created.Count + 1 == FailCreating)
            {
                FailCreating = null;
                throw new IOException($"Could not create {path}");
            }

            var file = new FakeRecordingFile(path, sequenceHeader, audioChannels);
            _created.Add(file);
            return file;
        }
    }
}

/// <summary>One file the recorder wrote. Its audio follows the same rule as an MP4 file's: one continuous run of samples.</summary>
internal sealed class FakeRecordingFile(string path, byte[] sequenceHeader, int audioChannels) : IRecordingFile
{
    private readonly PcmTrack _track = new(Math.Max(1, audioChannels));
    private int _finished;

    public string Path { get; } = path;

    public byte[] SequenceHeader { get; } = sequenceHeader;

    public bool WithAudio => AudioChannels > 0;

    /// <summary>The audio track's channels, as the recorder asked for them: 0 for none.</summary>
    public int AudioChannels { get; } = audioChannels;

    public long Duration { get; private set; }

    public long AudioEnd => _track.End;

    /// <summary>The video frames: their place on the file's timeline, and whether each is a key frame.</summary>
    public List<(long Time, long Duration, bool IsKeyFrame)> Video { get; } = [];

    /// <summary>The audio as it was handed over: the time it was given for, and its number of samples.</summary>
    public List<(long Time, int Samples)> Audio { get; } = [];

    /// <summary>The times <see cref="PadAudioTo"/> was asked to fill up to.</summary>
    public List<long> Padding { get; } = [];

    /// <summary>While set, every video write throws, like a full disk.</summary>
    public bool FailWrites { get; set; }

    /// <summary>How often the recorder finished the file: it should be once.</summary>
    public int TimesFinished => Volatile.Read(ref _finished);

    public void WriteVideo(ReadOnlySpan<byte> data, long time, long duration, bool isKeyFrame)
    {
        if (FailWrites)
        {
            throw new IOException("There is not enough space on the disk.");
        }

        Video.Add((time, duration, isKeyFrame));
        Duration = time + duration;
    }

    public void WriteAudio(long time, ReadOnlySpan<byte> pcm)
    {
        _track.StartAt(time);
        _track.Add(pcm);
        Audio.Add((time, pcm.Length / (PcmFormat.BytesPerSample * Math.Max(1, AudioChannels))));
    }

    public void PadAudioTo(long time)
    {
        Padding.Add(time);
        _track.PadTo(time, _track.Add);
    }

    public void Finish() => Interlocked.Increment(ref _finished);
}
