using Capture.TalkBack;

namespace Capture.Tests;

/// <summary>
/// The callers' sound as the speakers play it (<see cref="CallerMix"/>): each caller's own queue,
/// a little of it held back against uneven packets, the callers added together.
/// </summary>
public sealed class CallerMixTests
{
    [Fact]
    public void A_caller_is_heard_once_a_little_of_their_sound_is_waiting_then_in_order()
    {
        var mix = new CallerMix();
        mix.Add(1, Ramp(0, CallerMix.Prebuffer - 1));
        Assert.Equal(0, mix.Read(new short[480]));
        Assert.False(mix.IsEmpty);

        mix.Add(1, Ramp(CallerMix.Prebuffer - 1, 1));
        short[] output = new short[480];
        Assert.Equal(1, mix.Read(output));
        Assert.Equal(Ramp(0, 480), output);
        Assert.Equal(1, mix.Read(output));
        Assert.Equal(Ramp(480, 480), output);
    }

    [Fact]
    public void Callers_are_added_together_without_wrapping_round()
    {
        var mix = new CallerMix();
        mix.Add(1, Constant(1000, CallerMix.Prebuffer));
        mix.Add(2, Constant(2000, CallerMix.Prebuffer));
        mix.Add(3, Constant(30000, CallerMix.Prebuffer));
        short[] output = new short[100];
        Assert.Equal(3, mix.Read(output));
        Assert.All(output, sample => Assert.Equal(short.MaxValue, sample));

        mix.Remove(3);
        Assert.Equal(2, mix.Read(output));
        Assert.All(output, sample => Assert.Equal(3000, sample));
    }

    [Fact]
    public void A_caller_who_runs_dry_is_silent_and_waits_again_for_a_little_to_be_waiting()
    {
        var mix = new CallerMix();
        mix.Add(1, Constant(500, CallerMix.Prebuffer));
        short[] output = new short[CallerMix.Prebuffer + 10];
        Assert.Equal(1, mix.Read(output));
        Assert.All(output.Take(CallerMix.Prebuffer), sample => Assert.Equal(500, sample));
        Assert.All(output.Skip(CallerMix.Prebuffer), sample => Assert.Equal(0, sample));
        Assert.True(mix.IsEmpty);

        mix.Add(1, Constant(500, 100));
        Assert.Equal(0, mix.Read(new short[50]));
    }

    [Fact]
    public void A_caller_far_ahead_loses_their_oldest_sound_so_that_they_are_heard_soon_after_they_speak()
    {
        var mix = new CallerMix();
        mix.Add(1, Ramp(0, CallerMix.MaxQueued + 1000));
        short[] output = new short[10];
        mix.Read(output);
        Assert.Equal(Ramp(1000, 10), output);
    }

    [Fact]
    public void A_caller_removed_is_heard_no_more()
    {
        var mix = new CallerMix();
        mix.Add(1, Constant(700, CallerMix.Prebuffer * 2));
        mix.Remove(1);
        short[] output = new short[100];
        Assert.Equal(0, mix.Read(output));
        Assert.All(output, sample => Assert.Equal(0, sample));
        Assert.True(mix.IsEmpty);
    }

    private static short[] Ramp(int start, int count) => [.. Enumerable.Range(start, count).Select(n => (short)(n % 30000))];

    private static short[] Constant(short value, int count) => [.. Enumerable.Repeat(value, count)];
}
