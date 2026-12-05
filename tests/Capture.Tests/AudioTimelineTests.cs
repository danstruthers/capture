using Capture.Audio;

namespace Capture.Tests;

/// <summary>A device's audio kept by the time it was captured: read back by that time, silence where nothing was written, and only the last few seconds kept.</summary>
public class AudioTimelineTests
{
    private const long Millisecond = 10_000; // session clock ticks
    private const int Rate = PcmFormat.SampleRate;
    private const int Frame = PcmFormat.SamplesPerFrame; // 20 ms

    private static short[] Ramp(int count, short first = 1) =>
        [.. Enumerable.Range(0, count).Select(i => (short)(first + i))];

    private static short[] Read(AudioTimeline timeline, long startSample, int count)
    {
        short[] samples = new short[count];
        timeline.Read(startSample, samples);
        return samples;
    }

    [Fact]
    public void Samples_are_read_back_at_the_time_they_were_captured()
    {
        var timeline = new AudioTimeline();

        timeline.Write(1000 * Millisecond, Ramp(Frame)); // one second in = sample Rate

        Assert.Equal(Ramp(Frame), Read(timeline, Rate, Frame));
    }

    [Fact]
    public void Anything_never_written_reads_as_silence()
    {
        var timeline = new AudioTimeline();
        timeline.Write(1000 * Millisecond, Ramp(Frame));

        Assert.All(Read(timeline, 0, Frame), sample => Assert.Equal(0, sample));       // before the data
        Assert.All(Read(timeline, Rate + Frame, Frame), sample => Assert.Equal(0, sample));    // after the data
        Assert.Equal(new short[Frame], Read(new AudioTimeline(), 0, Frame));             // nothing written at all
    }

    [Fact]
    public void Blocks_with_slightly_uneven_timestamps_stay_contiguous()
    {
        var timeline = new AudioTimeline();

        // Second block claims to start 5 ms late; that is jitter, not a gap.
        timeline.Write(1000 * Millisecond, Ramp(Frame));
        timeline.Write(1025 * Millisecond, Ramp(Frame, first: 1000));

        Assert.Equal([.. Ramp(Frame), .. Ramp(Frame, first: 1000)], Read(timeline, Rate, 2 * Frame));
    }

    [Fact]
    public void A_source_that_skips_ahead_leaves_silence_in_between()
    {
        var timeline = new AudioTimeline();

        timeline.Write(1000 * Millisecond, Ramp(Frame));
        timeline.Write(1520 * Millisecond, Ramp(Frame, first: 1000)); // 500 ms after the first block ended

        Assert.Equal(Ramp(Frame), Read(timeline, Rate, Frame));
        Assert.All(Read(timeline, Rate + Frame, Rate / 2), sample => Assert.Equal(0, sample));
        Assert.Equal(Ramp(Frame, first: 1000), Read(timeline, Rate * 152 / 100, Frame));
    }

    [Fact]
    public void A_gap_does_not_replay_audio_from_one_lap_of_the_buffer_earlier()
    {
        var timeline = new AudioTimeline();

        // Fill four seconds (the whole ring) with a non-zero value, then skip one second ahead.
        short[] loud = [.. Enumerable.Repeat((short)1234, Rate)];
        for (int second = 0; second < 4; second++)
        {
            timeline.Write(second * 1000 * Millisecond, loud);
        }

        timeline.Write(5000 * Millisecond, Ramp(Frame));

        Assert.All(Read(timeline, 4 * Rate, Rate), sample => Assert.Equal(0, sample));
        Assert.Equal(Ramp(Frame), Read(timeline, 5 * Rate, Frame));
    }

    [Fact]
    public void Audio_older_than_the_buffer_is_gone()
    {
        var timeline = new AudioTimeline();
        short[] loud = [.. Enumerable.Repeat((short)1234, Rate)];
        for (int second = 0; second < 6; second++)
        {
            timeline.Write(second * 1000 * Millisecond, loud);
        }

        Assert.All(Read(timeline, 0, Rate), sample => Assert.Equal(0, sample));          // overwritten long ago
        Assert.All(Read(timeline, 5 * Rate, Rate), sample => Assert.Equal(1234, sample)); // still there
    }
}
