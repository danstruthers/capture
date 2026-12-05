using Capture.Audio;

namespace Capture.Tests;

/// <summary>
/// The limiter that brings a sum of devices into 16 bits: loud sound is turned down to just under
/// full scale, smoothly and in time, quiet sound is left alone, and the gain comes back afterwards.
/// </summary>
public sealed class PeakLimiterTests
{
    private const int Rate = PcmFormat.SampleRate;
    private const int Frame = PcmFormat.SamplesPerFrame;

    [Fact]
    public void Sound_under_the_ceiling_passes_through_unchanged()
    {
        var random = new Random(7);
        int[] input = [.. Sine(amplitude: 20000, frequency: 440, seconds: 1).Select(sample => sample + random.Next(-5000, 5000))];
        Assert.Contains(input, sample => Math.Abs(sample) > 24000);

        Assert.Equal(input.Select(sample => (short)sample), Limit(input));
    }

    [Fact]
    public void A_sum_too_loud_for_16_bits_stays_under_the_ceiling_and_is_turned_down_only_as_far_as_that()
    {
        // Two devices loud at once: peaks of nearly four times full scale.
        int[] input = Add(Sine(amplitude: 60000, frequency: 200, seconds: 1), Sine(amplitude: 60000, frequency: 330, seconds: 1));
        short[] output = Limit(input);

        Assert.All(output, sample => Assert.InRange(sample, -PeakLimiter.Ceiling, PeakLimiter.Ceiling));
        Assert.InRange(output.Max(sample => Math.Abs((int)sample)), PeakLimiter.Ceiling * 0.98, PeakLimiter.Ceiling);
    }

    [Fact]
    public void The_gain_comes_down_smoothly_before_a_peak_even_one_at_the_start_of_a_frame()
    {
        // A steady quiet level for ten frames, then suddenly six times too loud, from the first sample of a frame.
        int[] input = [.. Enumerable.Repeat(3000, Rate / 5), .. Sine(amplitude: 180000, frequency: 300, seconds: 0.2)];
        short[] output = Limit(input);
        Assert.All(output, sample => Assert.InRange(sample, -PeakLimiter.Ceiling, PeakLimiter.Ceiling));

        // The gain (output over input, where the input is loud enough to measure it) never steps:
        // it changes by at most what ramping down over the look-ahead takes. Clipping would step.
        double steepest = 1.0 / (PeakLimiter.Lookahead + 1) + 0.002;
        double? last = null;
        for (int i = 0; i < input.Length; i++)
        {
            double? gain = Math.Abs(input[i]) >= 2000 ? (double)output[i] / input[i] : null;
            if (gain is { } now && last is { } before)
            {
                Assert.True(Math.Abs(now - before) <= steepest, $"the gain stepped from {before:0.000} to {now:0.000} at sample {i}");
            }

            last = gain;
        }

        // The frame before the loud one saw it coming, and had begun to turn down by its end.
        int boundary = Rate / 5;
        Assert.Equal(input[..(boundary - PeakLimiter.Lookahead - 1)].Select(sample => (short)sample), output[..(boundary - PeakLimiter.Lookahead - 1)]);
        Assert.True(Math.Abs(output[boundary - 1]) < Math.Abs(input[boundary - 1]) * 0.5, $"{output[boundary - 1]} for {input[boundary - 1]} just before the loud frame");
    }

    [Fact]
    public void After_a_loud_passage_the_gain_comes_back_and_quiet_sound_passes_unchanged_again()
    {
        int[] loud = Sine(amplitude: 100000, frequency: 250, seconds: 0.2);
        int[] quiet = Sine(amplitude: 10000, frequency: 250, seconds: 2, from: loud.Length);
        short[] output = Limit([.. loud, .. quiet]);

        // Most of the way back within a third of a second, and all of it within a second and a half.
        double Level(double from, double to) => output[(loud.Length + (int)(from * Rate))..(loud.Length + (int)(to * Rate))].Max(sample => Math.Abs((int)sample));
        Assert.InRange(Level(0.3, 0.4), 9000, 10000);
        Assert.Equal(quiet[(int)(1.5 * Rate)..].Select(sample => (short)sample), output[(loud.Length + (int)(1.5 * Rate))..]);
    }

    [Fact]
    public void After_a_reset_the_sound_does_not_follow_on_from_what_came_before()
    {
        var limiter = new PeakLimiter();
        Limit(Sine(amplitude: 100000, frequency: 250, seconds: 0.2), limiter);
        limiter.Reset();

        // Quiet sound is not held down by the loud sound before the reset.
        int[] quiet = Sine(amplitude: 10000, frequency: 250, seconds: 0.1);
        Assert.Equal(quiet.Select(sample => (short)sample), Limit(quiet, limiter));

        // And a steady level too loud from the first sample is at the ceiling from the first sample.
        limiter.Reset();
        short[] steady = Limit([.. Enumerable.Repeat(-50000, 2 * Frame)], limiter);
        Assert.All(steady, sample => Assert.Equal(-PeakLimiter.Ceiling, sample));
    }

    /// <summary>The signal through a limiter in 20 ms frames, each given the look-ahead that follows it, as the mixer does.</summary>
    private static short[] Limit(int[] signal, PeakLimiter? limiter = null)
    {
        limiter ??= new PeakLimiter();
        short[] output = new short[signal.Length];
        for (int at = 0; at < signal.Length; at += Frame)
        {
            int length = Math.Min(Frame, signal.Length - at);
            int ahead = Math.Min(PeakLimiter.Lookahead, signal.Length - at - length);
            limiter.Process(signal.AsSpan(at, length), signal.AsSpan(at + length, ahead), output.AsSpan(at, length));
        }

        return output;
    }

    /// <summary>A sine, as a device sum (which can go beyond 16 bits), from sample <paramref name="from"/> of a longer signal so that it joins on.</summary>
    private static int[] Sine(double amplitude, double frequency, double seconds, int from = 0) =>
        [.. Enumerable.Range(from, (int)(seconds * Rate)).Select(i => (int)Math.Round(amplitude * Math.Sin(2 * Math.PI * frequency * i / Rate)))];

    private static int[] Add(int[] a, int[] b) => [.. a.Zip(b, (x, y) => x + y)];
}
