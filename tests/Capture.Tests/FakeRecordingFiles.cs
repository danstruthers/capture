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

    public FakeRecordingFile Single() => Assert.Single(Created);

    public FakeRecordingFile Named(string name) => Created.Single(file => Path.GetFileName(file.Path) == name);

    /// <summary>The free space the recorder is told about; null for "unknown".</summary>
    public long? FreeSpace
    {
        get => Interlocked.Read(ref _freeSpace) is var free && free >= 0 ? free : null;
        set => Interlocked.Exchange(ref _freeSpace, value ?? -1);
    }

    public Mp4Recorder NewRecorder(string? output = "take.mp4", TimeSpan? segmentLength = null, bool hasAudio = true, TimeSpan? audioGrace = null) =>
        new(Folder, output, segmentLength, overwrite: false, hasAudio, Create, Existing.Contains, _ => FreeSpace, CreateFolder, pauses: Pauses)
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

    private IRecordingFile Create(string path, H264EncoderConfig video, byte[] sequenceHeader, bool withAudio)
    {
        lock (_lock)
        {
            if (_created.Count + 1 == FailCreating)
            {
                FailCreating = null;
                throw new IOException($"Could not create {path}");
            }

            var file = new FakeRecordingFile(path, sequenceHeader, withAudio);
            _created.Add(file);
            return file;
        }
    }
}

/// <summary>One file the recorder wrote. Its audio follows the same rule as an MP4 file's: one continuous run of samples.</summary>
internal sealed class FakeRecordingFile(string path, byte[] sequenceHeader, bool withAudio) : IRecordingFile
{
    private long? _audioOrigin;
    private long _audioSamples;
    private int _finished;

    public string Path { get; } = path;

    public byte[] SequenceHeader { get; } = sequenceHeader;

    public bool WithAudio { get; } = withAudio;

    public long Duration { get; private set; }

    public long AudioEnd => (_audioOrigin ?? 0) + _audioSamples * MediaClock.TicksPerSecond / PcmFormat.SampleRate;

    /// <summary>The video frames: their place on the file's timeline, and whether each is a key frame.</summary>
    public List<(long Time, long Duration, bool IsKeyFrame)> Video { get; } = [];

    /// <summary>The audio as it was handed over: the time it was given for, and its number of samples.</summary>
    public List<(long Time, int Samples)> Audio { get; } = [];

    /// <summary>The times <see cref="PadAudioTo"/> was asked to fill up to.</summary>
    public List<long> Padding { get; } = [];

    /// <summary>While set, every video write throws, like a full disk.</summary>
    public bool FailWrites { get; set; }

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
        _audioOrigin ??= time;
        Audio.Add((time, pcm.Length / 2));
        _audioSamples += pcm.Length / 2;
    }

    public bool PadAudioTo(long time)
    {
        Padding.Add(time);
        _audioOrigin ??= 0;
        long gap = time - AudioEnd;
        if (gap < 0)
        {
            return false;
        }

        _audioSamples += gap * PcmFormat.SampleRate / MediaClock.TicksPerSecond;
        return true;
    }

    public void Finish() => Interlocked.Increment(ref _finished);
}
