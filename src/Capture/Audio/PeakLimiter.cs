namespace Capture.Audio;

/// <summary>
/// Brings a sum of devices into 16 bits without clipping it: a peak limiter that turns the sound
/// down, smoothly, just as far as keeps its peaks under <see cref="Ceiling"/> (-1 dBFS), and back
/// up over a fraction of a second once they have passed. Sound that stays under the ceiling passes
/// through unchanged.
/// <para>
/// It looks ahead: the gain comes down over the <see cref="Lookahead"/> samples (1 ms) before a
/// peak, so that it never steps. Rather than delaying the sound by that much, it is given the
/// samples that follow each frame along with the frame (the mixer can read them: it mixes a little
/// behind real time), so the sound keeps its timing, sample for sample. Those samples set only the
/// gain; they are not output until their own frame comes.
/// </para>
/// <para>
/// How: each sample asks for the gain that brings it down to the ceiling (1 if it is under). The
/// gain wanted at a sample is the least asked for by it and the <see cref="Lookahead"/> samples
/// after it, and it rises back towards 1 at the release rate, never faster. The gain applied is the
/// average of the gain wanted over the sample and the <see cref="Lookahead"/> before it: it ramps
/// down ahead of a peak and has reached what the peak asks for when the peak comes.
/// </para>
/// <para>Threads: one at a time (the mixer's).</para>
/// </summary>
internal sealed class PeakLimiter
{
    /// <summary>The loudest a sample comes out: -1 dBFS (32767 × 10^(-1/20) is 29203.6).</summary>
    public const int Ceiling = 29203;

    /// <summary>How far ahead a peak is seen, and over how many samples the gain comes down: 1 ms.</summary>
    public const int Lookahead = PcmFormat.SampleRate / 1000;

    // The gain comes back up, after a peak, most of the way (all but 1/e) in this time.
    private const double ReleaseSeconds = 0.1;

    // A gain this close to 1 is taken as 1: a third of a step of 16 bits at full scale.
    private const double Unity = 1 - 1e-5;

    private static readonly double Release = 1 - Math.Exp(-1 / (ReleaseSeconds * PcmFormat.SampleRate));

    // The gain wanted at the Lookahead samples before the frame, then at the frame's samples.
    private double[] _wanted = [.. Enumerable.Repeat(1.0, Lookahead)];

    // The gain each sample of the frame, and of the samples after it, asks for.
    private double[] _asked = [];

    private double _lastWanted = 1;
    private bool _resting = true; // the gain is 1 and wanted to be: quiet sound passes straight through
    private bool _fresh = true;   // nothing has come before: the gain need not ramp from anything

    /// <summary>
    /// Limits a frame: <paramref name="samples"/> to <paramref name="output"/>, which is as long,
    /// carrying on from the frame before. <paramref name="ahead"/> is the sound that follows the
    /// frame, up to <see cref="Lookahead"/> samples of it; what is missing counts as silence.
    /// </summary>
    public void Process(ReadOnlySpan<int> samples, ReadOnlySpan<int> ahead, Span<short> output)
    {
        if (output.Length != samples.Length)
        {
            throw new ArgumentException($"The output has {output.Length} samples, not {samples.Length}.", nameof(output));
        }

        int count = samples.Length;
        if (_asked.Length < count + Lookahead)
        {
            _asked = new double[count + Lookahead];
            Array.Resize(ref _wanted, Lookahead + count);
        }

        bool loud = false;
        for (int i = 0; i < count + Lookahead; i++)
        {
            int sample = i < count ? samples[i] : i - count < ahead.Length ? ahead[i - count] : 0;
            double level = Math.Abs((double)sample);
            loud |= level > Ceiling;
            _asked[i] = level > Ceiling ? Ceiling / level : 1;
        }

        if (!loud && _resting)
        {
            for (int i = 0; i < count; i++)
            {
                output[i] = (short)samples[i];
            }

            _fresh = false;
            return;
        }

        for (int i = 0; i < count; i++)
        {
            double asked = 1;
            for (int j = i; j <= i + Lookahead; j++)
            {
                asked = Math.Min(asked, _asked[j]);
            }

            double released = _lastWanted + (1 - _lastWanted) * Release;
            _lastWanted = Math.Min(asked, released >= Unity ? 1 : released);
            _wanted[Lookahead + i] = _lastWanted;
        }

        if (_fresh)
        {
            Array.Fill(_wanted, _wanted[Lookahead], 0, Lookahead);
            _fresh = false;
        }

        double sum = 0;
        for (int i = 0; i <= Lookahead; i++)
        {
            sum += _wanted[i];
        }

        for (int i = 0; i < count; i++)
        {
            double gain = sum / (Lookahead + 1);
            output[i] = (short)Math.Clamp(Math.Round(samples[i] * gain), -Ceiling, Ceiling);
            if (i + 1 < count)
            {
                sum += _wanted[i + Lookahead + 1] - _wanted[i];
            }
        }

        Array.Copy(_wanted, count, _wanted, 0, Lookahead);
        _resting = _lastWanted == 1 && AllUnity(_wanted.AsSpan(0, Lookahead));
    }

    /// <summary>Forgets the sound before: the next frame does not follow on from it (the mixer started again, or skipped).</summary>
    public void Reset()
    {
        Array.Fill(_wanted, 1);
        _lastWanted = 1;
        _resting = true;
        _fresh = true;
    }

    private static bool AllUnity(ReadOnlySpan<double> gains)
    {
        foreach (double gain in gains)
        {
            if (gain != 1)
            {
                return false;
            }
        }

        return true;
    }
}
