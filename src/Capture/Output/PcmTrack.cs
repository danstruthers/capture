using Capture.Audio;

namespace Capture.Output;

/// <summary>Writes a block of PCM (<see cref="PcmFormat"/>, in the track's channels) to a recording file's audio track.</summary>
internal delegate void PcmWriter(ReadOnlySpan<byte> pcm);

/// <summary>
/// Where a recording file's audio is on the file's own timeline, in samples of
/// <see cref="PcmFormat"/>: it starts at the first block's time (or at the start of the file, when
/// silence comes first), and each block follows straight on from the one before. Both MP4 writers
/// keep their track with it, so that they place the sound alike. A sample of a track with two
/// channels is one of each (four bytes).
/// </summary>
/// <param name="channels">The track's channels: 1, or 2 when the recordings are split.</param>
internal sealed class PcmTrack(int channels)
{
    private readonly int _bytesPerSample = PcmFormat.BytesPerSample * channels;
    private long _origin = -1;

    /// <summary>Where the audio starts, in samples from the start of the file; 0 until any is placed.</summary>
    public long Origin => Math.Max(0, _origin);

    /// <summary>The samples placed so far.</summary>
    public long Samples { get; private set; }

    /// <summary>Where the audio placed so far ends, in ticks (100 ns) from the start of the file; 0 until any is.</summary>
    public long End => PcmFormat.SampleToTime(Origin + Samples);

    /// <summary>Starts the track at <paramref name="time"/> (ticks), the first block's time; once it has started, does nothing.</summary>
    public void StartAt(long time)
    {
        if (_origin < 0)
        {
            _origin = PcmFormat.TimeToSample(time);
        }
    }

    /// <summary>Counts a block as placed, straight after what came before.</summary>
    public void Add(ReadOnlySpan<byte> pcm) => Samples += pcm.Length / _bytesPerSample;

    /// <summary>How long a block is, in ticks (100 ns).</summary>
    public long DurationOf(ReadOnlySpan<byte> pcm) => PcmFormat.SampleToTime(pcm.Length / _bytesPerSample);

    /// <summary>
    /// Fills the track with silence up to <paramref name="time"/> (ticks), passing it to
    /// <paramref name="write"/> a second at most at a time; the writer places each block and
    /// <see cref="Add"/>s it. A track with nothing in it is filled from the start of the file.
    /// Writes nothing if the track already reaches past that time.
    /// </summary>
    public void PadTo(long time, PcmWriter write)
    {
        if (_origin < 0)
        {
            _origin = 0;
        }

        long samples = PcmFormat.TimeToSample(Math.Max(0, time - End));
        byte[] silence = new byte[Math.Min(samples, PcmFormat.SampleRate) * _bytesPerSample];
        while (samples > 0)
        {
            int count = (int)Math.Min(samples, PcmFormat.SampleRate);
            write(silence.AsSpan(0, count * _bytesPerSample));
            samples -= count;
        }
    }
}
