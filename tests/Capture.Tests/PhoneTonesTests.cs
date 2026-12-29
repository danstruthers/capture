using Capture.Audio;
using Capture.Phone;

namespace Capture.Tests;

/// <summary>The phone's tones (<see cref="PhoneTones"/>, R37): above all, that a call ringing here is heard, and is not taken for one ringing at the far end.</summary>
public sealed class PhoneTonesTests
{
    private const int OnFrames = 100, CycleFrames = 300; // 2 s in every 6

    [Fact]
    public void A_call_ringing_here_warbles_between_two_high_notes_the_far_ends_ring_has_none_of()
    {
        // One note at a time, in turns of 50 ms: 784 Hz (from where it is no longer fading in), then 988 Hz.
        short[] ring = Samples(PhoneTone.Ring, 0, OnFrames);
        foreach ((short[] turn, double note, double other) in new[] { (ring[480..2400], 784.0, 988.0), (ring[2400..4800], 988.0, 784.0), (ring[4800..7200], 784.0, 988.0) })
        {
            Assert.InRange(Strength(turn, note), 0.45, 0.55);
            Assert.InRange(Strength(turn, other), 0, 0.1);
            Assert.InRange(Strength(turn, 440), 0, 0.03);
            Assert.InRange(Strength(turn, 480), 0, 0.03);
        }

        short[] ringback = Samples(PhoneTone.Ringback, 0, OnFrames);
        Assert.InRange(Strength(ringback, 440), 0.045, 0.055);
        Assert.InRange(Strength(ringback, 480), 0.045, 0.055);
        Assert.InRange(Strength(ringback, 784), 0, 0.005);
        Assert.InRange(Strength(ringback, 988), 0, 0.005);
    }

    [Fact]
    public void The_ring_is_several_times_louder_than_the_far_ends()
    {
        Assert.InRange(Peak(Samples(PhoneTone.Ring, 0, OnFrames)), 0.45, 0.55);
        Assert.InRange(Peak(Samples(PhoneTone.Ringback, 0, OnFrames)), 0.08, 0.11);
    }

    [Fact]
    public void It_rings_two_seconds_in_every_six_over_and_over()
    {
        foreach (PhoneTone tone in new[] { PhoneTone.Ring, PhoneTone.Ringback })
        {
            Assert.All(Enumerable.Range(0, OnFrames), frame => Assert.Contains(PhoneTones.Frame(tone, frame), sample => sample != 0));
            Assert.All(Enumerable.Range(OnFrames, CycleFrames - OnFrames), frame => Assert.All(PhoneTones.Frame(tone, frame), sample => Assert.Equal(0, sample)));
        }

        Assert.Equal(PhoneTones.Frame(PhoneTone.Ring, 7), PhoneTones.Frame(PhoneTone.Ring, CycleFrames + 7));
        Assert.Equal(PhoneTones.Frame(PhoneTone.Ring, 7), PhoneTones.Frame(PhoneTone.Ring, (1000L * CycleFrames) + 7));
    }

    [Fact]
    public void The_ring_has_no_clicks_as_it_starts_changes_note_and_stops()
    {
        // A 988 Hz note as loud moves 0.065 of full scale from one sample to the next; a jump, more.
        short[] ring = Samples(PhoneTone.Ring, 0, OnFrames + 1);
        int largest = 0;
        for (int i = 1; i < ring.Length; i++)
        {
            largest = Math.Max(largest, Math.Abs(ring[i] - ring[i - 1]));
        }

        Assert.InRange(largest / (double)short.MaxValue, 0.05, 0.07);
        Assert.Equal(0, ring[0]);
        Assert.True(Math.Abs((int)ring[(OnFrames * PcmFormat.SamplesPerFrame) - 1]) < 200);
    }

    [Fact]
    public void A_second_call_beeps_softly_under_the_conversation_and_no_tone_is_silence()
    {
        Assert.InRange(Peak(Samples(PhoneTone.CallWaiting, 0, 15)), 0.12, 0.16);
        Assert.Equal(0, Peak(Samples(PhoneTone.CallWaiting, 15, 485)));
        Assert.Equal(0, Peak(Samples(PhoneTone.None, 0, 10)));
    }

    private static short[] Samples(PhoneTone tone, int from, int frames) => [.. Enumerable.Range(from, frames).SelectMany(frame => PhoneTones.Frame(tone, frame))];

    private static double Peak(short[] samples) => samples.Max(sample => Math.Abs((int)sample)) / (double)short.MaxValue;

    /// <summary>How strong a note is in the samples, as its amplitude (1 for a full-scale sine).</summary>
    private static double Strength(short[] samples, double hertz)
    {
        double real = 0, imaginary = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double angle = 2 * Math.PI * hertz * i / PcmFormat.SampleRate;
            real += samples[i] * Math.Cos(angle);
            imaginary += samples[i] * Math.Sin(angle);
        }

        return 2 * Math.Sqrt((real * real) + (imaginary * imaginary)) / samples.Length / short.MaxValue;
    }
}
