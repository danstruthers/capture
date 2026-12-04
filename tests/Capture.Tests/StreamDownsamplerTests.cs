using Capture.Audio;

namespace Capture.Tests;

/// <summary>Cutting the 48 kHz mix down to the 8 kHz viewers get (<see cref="StreamDownsampler"/>).</summary>
public sealed class StreamDownsamplerTests
{
    private const double Amplitude = 10_000;

    [Theory]
    [InlineData(300)]
    [InlineData(1000)]
    [InlineData(2800)]
    public void Tones_in_the_speech_band_come_through_at_their_own_level_and_pitch(double hz)
    {
        short[] output = Downsample(Tone(hz, seconds: 1));

        // Past the filter's first frame, the output is the same tone sampled at 8 kHz.
        double[] expected = [.. Enumerable.Range(0, output.Length).Select(n => Amplitude * Math.Sin(2 * Math.PI * hz * n / StreamFormat.SampleRate))];
        double level = Level(output, expected);
        Assert.InRange(level, 0.95, 1.05); // relative to the input's
        Assert.InRange(Correlation(output[StreamFormat.SamplesPerFrame..], expected[StreamFormat.SamplesPerFrame..], lag: 24), 0.99, 1.0); // delayed by 3 ms
    }

    [Theory]
    [InlineData(4500)]  // would come out as 3.5 kHz
    [InlineData(6000)]  // as 2 kHz
    [InlineData(12000)] // as nothing, a steady level
    public void Tones_above_4_kHz_do_not_fold_back_into_what_viewers_hear(double hz)
    {
        short[] output = Downsample(Tone(hz, seconds: 1));
        double rms = Math.Sqrt(output.Skip(StreamFormat.SamplesPerFrame).Average(sample => (double)sample * sample));
        Assert.True(rms < Amplitude / Math.Sqrt(2) / 1000, $"{hz} Hz comes through at {rms:0.0} RMS"); // below -60 dB
    }

    [Fact]
    public void Each_frame_becomes_a_sixth_as_many_samples_and_frames_that_follow_on_are_joined()
    {
        var downsampler = new StreamDownsampler();
        short[] steady = [.. Enumerable.Repeat((short)1000, PcmFormat.SamplesPerFrame)];

        short[] first = downsampler.Process(new AudioFrame { Samples = steady, Timestamp = 0 });
        short[] second = downsampler.Process(new AudioFrame { Samples = steady, Timestamp = PcmFormat.FrameDuration });

        Assert.Equal(StreamFormat.SamplesPerFrame, first.Length);
        Assert.True(first[0] < 1000, "the first frame starts from silence");
        Assert.All(second, sample => Assert.InRange(sample, 999, 1001)); // no seam between frames

        // After a gap it starts from silence again, rather than carry on from audio long gone.
        short[] afterGap = downsampler.Process(new AudioFrame { Samples = new short[PcmFormat.SamplesPerFrame], Timestamp = 10 * PcmFormat.FrameDuration });
        Assert.All(afterGap, sample => Assert.Equal(0, sample));
    }

    [Fact]
    public void A_frame_of_another_size_is_refused()
    {
        Assert.Throws<ArgumentException>(() => new StreamDownsampler().Process(new AudioFrame { Samples = new short[160], Timestamp = 0 }));
    }

    private static short[] Tone(double hz, double seconds) =>
        [.. Enumerable.Range(0, (int)(seconds * PcmFormat.SampleRate)).Select(i => (short)Math.Round(Amplitude * Math.Sin(2 * Math.PI * hz * i / PcmFormat.SampleRate)))];

    private static short[] Downsample(short[] input)
    {
        var downsampler = new StreamDownsampler();
        var output = new List<short>();
        for (int frame = 0; frame * PcmFormat.SamplesPerFrame < input.Length; frame++)
        {
            short[] samples = input[(frame * PcmFormat.SamplesPerFrame)..((frame + 1) * PcmFormat.SamplesPerFrame)];
            output.AddRange(downsampler.Process(new AudioFrame { Samples = samples, Timestamp = frame * PcmFormat.FrameDuration }));
        }

        return [.. output];
    }

    /// <summary>The output's level relative to the expected tone's, past the first frame.</summary>
    private static double Level(short[] output, double[] expected)
    {
        double rms(IEnumerable<double> values) => Math.Sqrt(values.Average(value => value * value));
        return rms(output.Skip(StreamFormat.SamplesPerFrame).Select(sample => (double)sample)) / rms(expected.Skip(StreamFormat.SamplesPerFrame));
    }

    /// <summary>How alike the output is to the expected tone delayed by <paramref name="lag"/> samples: 1 is the same shape.</summary>
    private static double Correlation(short[] output, double[] expected, int lag)
    {
        double sum = 0, outputPower = 0, expectedPower = 0;
        for (int n = lag; n < output.Length; n++)
        {
            sum += output[n] * expected[n - lag];
            outputPower += (double)output[n] * output[n];
            expectedPower += expected[n - lag] * expected[n - lag];
        }

        return sum / Math.Sqrt(outputPower * expectedPower);
    }
}
