namespace Capture.Audio;

/// <summary>
/// The audio format the capture works in: 16-bit linear PCM, 48 kHz, mono. Each device is
/// converted to it, the mix is made in it, and the recordings have it, as AAC: in one channel, or
/// in two side by side when they are split (<see cref="AudioChannels.Split"/>). Viewers over
/// WebRTC get the mix as Opus at this rate (<see cref="Capture.Output.WebRtcAudio"/>), or cut down to
/// <see cref="StreamFormat"/> as G.711, and viewers in JPEG mode get it cut down to that as PCM.
/// </summary>
internal static class PcmFormat
{
    /// <summary>Samples a second.</summary>
    public const int SampleRate = 48000;

    /// <summary>One channel: every device is converted to mono, and the mix is mono.</summary>
    public const int Channels = 1;

    /// <summary>Bytes in one sample of one channel (16-bit). A sample of two channels takes twice as many.</summary>
    public const int BytesPerSample = 2;

    /// <summary>The mix is made, recorded and sent in frames of 20 ms: this many a second.</summary>
    public const int FramesPerSecond = 50;

    /// <summary>Samples in one 20 ms frame.</summary>
    public const int SamplesPerFrame = SampleRate / FramesPerSecond;

    /// <summary>Length of one frame in 100 ns units.</summary>
    public const long FrameDuration = MediaClock.TicksPerSecond / FramesPerSecond;

    /// <summary>A time (100 ns ticks) as a number of samples, rounded down.</summary>
    public static long TimeToSample(long time) => time * SampleRate / MediaClock.TicksPerSecond;

    /// <summary>A number of samples as a time (100 ns ticks), rounded down.</summary>
    public static long SampleToTime(long samples) => samples * MediaClock.TicksPerSecond / SampleRate;

    /// <summary>A device's own format, for display: "48000 Hz, 2 ch, 32-bit float".</summary>
    /// <param name="sampleType">"float", "PCM", or what else the device delivers.</param>
    public static string Describe(int sampleRate, int channels, int bitsPerSample, string sampleType) =>
        $"{sampleRate} Hz, {channels} ch, {bitsPerSample}-bit {sampleType}";
}

/// <summary>
/// The audio viewers get in JPEG mode, and over WebRTC from a browser that does not take Opus:
/// 16-bit PCM at 8 kHz, mono, in the same 20 ms frames. G.711 over WebRTC takes only 8 kHz, and PCM
/// over the WebSocket is kept as small. Made from the mix by <see cref="StreamDownsampler"/>.
/// </summary>
internal static class StreamFormat
{
    /// <summary>Samples a second.</summary>
    public const int SampleRate = 8000;

    /// <summary>Samples in one 20 ms frame.</summary>
    public const int SamplesPerFrame = SampleRate / PcmFormat.FramesPerSecond;

    /// <summary>How many samples of the mix make one of the stream.</summary>
    public const int Factor = PcmFormat.SampleRate / SampleRate;
}

/// <summary>20 ms of audio in <see cref="PcmFormat"/>.</summary>
internal sealed class AudioFrame
{
    private readonly short[]? _recorded;

    /// <summary>The frame's <see cref="PcmFormat.SamplesPerFrame"/> samples: the mix of every device, which viewers get.</summary>
    public required short[] Samples { get; init; }

    /// <summary>
    /// What the recordings get: <see cref="Samples"/> unless the recordings are split
    /// (<see cref="AudioChannels.Split"/>); then two channels, a sample of each in turn (left, right,
    /// left, ...), the recording devices on the left and the playback devices on the right.
    /// </summary>
    public short[] Recorded
    {
        get => _recorded ?? Samples;
        init => _recorded = value;
    }

    /// <summary>How many channels <see cref="Recorded"/> has: 1, or 2 when the recordings are split.</summary>
    public int RecordedChannels => Recorded.Length / PcmFormat.SamplesPerFrame;

    /// <summary>Capture time of the first sample on the session clock (100 ns units).</summary>
    public required long Timestamp { get; init; }

    /// <summary>The frame's length: always <see cref="PcmFormat.FrameDuration"/>.</summary>
    public long Duration => PcmFormat.FrameDuration;
}
