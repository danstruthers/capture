namespace Capture.Audio;

/// <summary>
/// Cuts the 48 kHz mix down to the 8 kHz of JPEG mode and G.711 (<see cref="StreamFormat"/>), or to
/// the 16 kHz of G.722 (<see cref="Wideband"/>), one 20 ms frame at a time: a low-pass filter (a
/// Blackman-windowed sinc, flat to about 3 kHz, half way down at 3.5 kHz, and stopping what would
/// fold back from above 4 kHz; at 16 kHz, twice those) and then every sixth (or third) sample. The
/// filter carries its last samples from one frame to the next, so frames that follow on are joined
/// seamlessly; after a gap it starts again from silence. The filter delays the sound by 3 ms, which
/// is not corrected. Not thread-safe: the mixer's thread calls it.
/// </summary>
internal sealed class StreamDownsampler
{
    /// <summary>The factor for 16 kHz, as G.722 takes.</summary>
    public const int Wideband = PcmFormat.SampleRate / 16000;

    private const int TapCount = 289;

    /// <summary>Where the filter is half way down, as a share of the rate it cuts to: 3.5 kHz at 8 kHz.</summary>
    private const double Cutoff = 3500.0 / StreamFormat.SampleRate;

    private static readonly float[] NarrowbandTaps = Design(StreamFormat.Factor);
    private static readonly float[] WidebandTaps = Design(Wideband);

    private readonly int _factor;
    private readonly float[] _taps;

    // The last TapCount - 1 samples of the frame before, then this frame's.
    private readonly float[] _window = new float[TapCount - 1 + PcmFormat.SamplesPerFrame];
    private long _nextTimestamp = long.MinValue;

    /// <param name="factor">How many times fewer samples it makes: 6, for 8 kHz, unless given; <see cref="Wideband"/> for 16 kHz.</param>
    public StreamDownsampler(int factor = StreamFormat.Factor)
    {
        _factor = factor;
        _taps = factor switch
        {
            StreamFormat.Factor => NarrowbandTaps,
            Wideband => WidebandTaps,
            _ => throw new ArgumentOutOfRangeException(nameof(factor), factor, $"It cuts to 8 kHz ({StreamFormat.Factor}) or 16 kHz ({Wideband})."),
        };
    }

    /// <summary>The frame at 8 kHz (or 16 kHz): a sixth (or a third) as many samples, at the same time.</summary>
    public short[] Process(AudioFrame frame)
    {
        short[] input = frame.Samples;
        if (input.Length != PcmFormat.SamplesPerFrame)
        {
            throw new ArgumentException($"A frame has {PcmFormat.SamplesPerFrame} samples, not {input.Length}.", nameof(frame));
        }

        if (frame.Timestamp != _nextTimestamp)
        {
            Array.Clear(_window, 0, TapCount - 1);
        }

        _nextTimestamp = frame.Timestamp + frame.Duration;
        for (int i = 0; i < input.Length; i++)
        {
            _window[TapCount - 1 + i] = input[i];
        }

        short[] output = new short[input.Length / _factor];
        ReadOnlySpan<float> taps = _taps;
        for (int n = 0; n < output.Length; n++)
        {
            ReadOnlySpan<float> window = _window.AsSpan(n * _factor, TapCount);
            float sum = 0;
            for (int j = 0; j < taps.Length; j++)
            {
                sum += taps[j] * window[j];
            }

            output[n] = (short)Math.Clamp(MathF.Round(sum), short.MinValue, short.MaxValue);
        }

        Array.Copy(_window, input.Length, _window, 0, TapCount - 1);
        return output;
    }

    /// <summary>The filter for a factor: symmetric, so it needs no reversing, and scaled to pass a steady level unchanged.</summary>
    private static float[] Design(int factor)
    {
        double cutoff = Cutoff / factor; // in cycles per sample at 48 kHz
        double[] taps = new double[TapCount];
        int middle = TapCount / 2;
        for (int i = 0; i < TapCount; i++)
        {
            int n = i - middle;
            double sinc = n == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * n) / (Math.PI * n);
            double blackman = 0.42 - (0.5 * Math.Cos(2 * Math.PI * i / (TapCount - 1))) + (0.08 * Math.Cos(4 * Math.PI * i / (TapCount - 1)));
            taps[i] = sinc * blackman;
        }

        double sum = taps.Sum();
        return [.. taps.Select(tap => (float)(tap / sum))];
    }
}
