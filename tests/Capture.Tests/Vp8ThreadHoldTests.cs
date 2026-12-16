using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// When a VP8 encoder put on one thread by a busy PC goes back to its usual threads
/// (<see cref="Vp8ThreadHold"/>): after the hold, once other programs leave the processors more
/// than half free; with the hold doubling, up to its most, each time the threads are starved again
/// soon after going back. And how other programs' share of the processors is worked out
/// (<see cref="OtherProgramsLoad"/>).
/// </summary>
public sealed class Vp8ThreadHoldTests
{
    private long _now = TimeSpan.FromHours(1).Ticks;

    [Fact]
    public void It_goes_back_after_the_hold_once_other_programs_leave_the_processors_more_than_half_free()
    {
        var hold = new Vp8ThreadHold();
        Assert.False(hold.OnOne);
        double? busy = 0.9;
        int asked = 0;
        double? OthersBusy()
        {
            asked++;
            return busy;
        }

        hold.Starved(_now);
        Assert.True(hold.OnOne);
        Assert.Equal(Vp8ThreadHold.InitialHold, hold.Hold);

        // Not during the hold, however calm the PC: the load is not even asked.
        Advance(Vp8ThreadHold.InitialHold - TimeSpan.FromSeconds(1));
        Assert.False(hold.GoesBack(_now, OthersBusy));
        Assert.Equal(0, asked);

        // After it, while other programs keep the PC busy: still on one, asked every 5 s.
        Advance(TimeSpan.FromSeconds(1));
        Assert.False(hold.GoesBack(_now, OthersBusy));
        Advance(TimeSpan.FromSeconds(1));
        Assert.False(hold.GoesBack(_now, OthersBusy));
        Assert.Equal(1, asked);

        // Unknown is not calm.
        busy = null;
        Advance(Vp8ThreadHold.CheckEvery);
        Assert.False(hold.GoesBack(_now, OthersBusy));

        busy = 0.49;
        Advance(Vp8ThreadHold.CheckEvery);
        Assert.True(hold.GoesBack(_now, OthersBusy));
        Assert.False(hold.OnOne);
        Assert.False(hold.GoesBack(_now + Vp8ThreadHold.MaxHold.Ticks, OthersBusy)); // only once
    }

    [Fact]
    public void Starved_again_soon_after_going_back_doubles_the_hold_up_to_its_most_and_later_it_starts_again()
    {
        var hold = new Vp8ThreadHold();
        var expected = new List<TimeSpan>();
        var held = new List<TimeSpan>();
        TimeSpan next = Vp8ThreadHold.InitialHold;
        for (int i = 0; i < 8; i++)
        {
            hold.Starved(_now);
            held.Add(hold.Hold);
            expected.Add(next);
            next = TimeSpan.FromTicks(Math.Min(next.Ticks * 2, Vp8ThreadHold.MaxHold.Ticks));
            Advance(hold.Hold + Vp8ThreadHold.CheckEvery);
            Assert.True(hold.GoesBack(_now, () => 0.1));
            Advance(TimeSpan.FromSeconds(20)); // starved again 20 s after going back
        }

        Assert.Equal(expected, held);
        Assert.Equal(Vp8ThreadHold.MaxHold, held[^1]);

        // Starved again long after going back: a new busy spell, held as the first was.
        Advance(Vp8ThreadHold.RelapseWindow);
        hold.Starved(_now);
        Assert.Equal(Vp8ThreadHold.InitialHold, hold.Hold);
    }

    [Theory]
    [InlineData(600, 400, 100, 0.3)]  // 40% busy, a quarter of it this process's: others 30%
    [InlineData(0, 800, 800, 0.0)]    // all busy, all of it this process
    [InlineData(100, 900, 0, 0.9)]
    [InlineData(100, 900, 950, 0.0)]  // this process's time read a little later than the PC's: never below 0
    public void Other_programs_share_is_the_busy_time_less_this_process_s_own(long idle, long busy, long own, double share)
    {
        Assert.Equal(share, OtherProgramsLoad.Share(idle, busy, own)!.Value, precision: 6);
    }

    [Fact]
    public void Other_programs_share_is_unknown_until_time_has_passed_and_then_between_0_and_1()
    {
        Assert.Null(OtherProgramsLoad.Share(0, 0, 0));
        var load = new OtherProgramsLoad();
        Assert.Null(load.Sample()); // the first time: nothing to compare with
        Thread.Sleep(100);
        Assert.InRange(load.Sample() ?? 0, 0, 1);
    }

    private void Advance(TimeSpan by) => _now += by.Ticks;
}
