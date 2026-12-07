using Capture.Output;

namespace Capture.Tests;

/// <summary>
/// The estimate of what a viewer's network takes (<see cref="CongestionController"/>): cut on lasting loss
/// and on a round trip that shows a queue, grown when neither, kept between the floor and the
/// ceiling; and when the viewer should get the reduced streams. Time is moved by the
/// test, a report at a time.
/// </summary>
public sealed class CongestionControllerTests
{
    private const long Ceiling = 4_000_000;
    private static readonly long Second = TimeSpan.TicksPerSecond;

    private long _now = 100 * TimeSpan.TicksPerSecond;

    [Fact]
    public void It_starts_at_the_ceiling_and_lasting_heavy_loss_cuts_it_by_half_the_lesser_share_of_the_last_two_reports()
    {
        var controller = new CongestionController(Ceiling, _now);
        Assert.Equal(Ceiling, controller.EstimateBps);
        Assert.False(controller.Reduced);

        Report(controller, 0.20);
        Assert.Equal(Ceiling, controller.EstimateBps); // one report: a few packets, or a moment's hold-up on a busy PC

        Report(controller, 0.20);
        Assert.Equal(3_600_000, controller.EstimateBps); // 1 - 0.5 * 0.2

        Report(controller, 0.50);
        Assert.Equal(3_240_000, controller.EstimateBps); // the lesser of 0.2 and 0.5

        Report(controller, 0.50);
        Assert.Equal(2_430_000, controller.EstimateBps); // 1 - 0.5 * 0.5
        Assert.True(controller.Reduced);
    }

    [Fact]
    public void A_lossy_report_between_clean_ones_cuts_nothing()
    {
        var controller = new CongestionController(Ceiling, _now);
        for (int i = 0; i < 10; i++)
        {
            Report(controller, 0.0);
            Report(controller, 0.6); // a still screen's report can cover a handful of packets
        }

        Assert.Equal(Ceiling, controller.EstimateBps);
        Assert.False(controller.Reduced);
    }

    [Fact]
    public void Reports_that_come_together_cut_it_once_a_round_trip()
    {
        var controller = new CongestionController(Ceiling, _now);
        Report(controller, 0.20, after: 0);
        Report(controller, 0.20, after: Second / 10); // another stream's report, a tenth of a second later
        Assert.Equal(3_600_000, controller.EstimateBps);

        Report(controller, 0.20, after: Second / 10);
        Assert.Equal(3_600_000, controller.EstimateBps); // within the round trip (and 300 ms) of the cut

        Report(controller, 0.20, after: Second / 2);
        Assert.Equal(3_240_000, controller.EstimateBps);
    }

    [Fact]
    public void Moderate_loss_keeps_it_and_little_loss_grows_it_by_8_percent_a_second_up_to_the_ceiling()
    {
        var controller = new CongestionController(Ceiling, _now);
        Lasting(controller, 0.5);
        long cut = controller.EstimateBps;
        Assert.True(cut < Ceiling);

        Report(controller, 0.05);
        Assert.Equal(cut, controller.EstimateBps);

        Report(controller, 0.01);
        AssertNear(cut * 1.08, controller.EstimateBps);
        Report(controller, 0.0, after: Second / 2);
        Assert.InRange(controller.EstimateBps, (long)(cut * 1.08 * 1.039), (long)(cut * 1.08 * 1.04)); // half a second: the square root of 1.08

        for (int i = 0; i < 30; i++)
        {
            Report(controller, 0.0);
        }

        Assert.Equal(Ceiling, controller.EstimateBps);
    }

    [Fact]
    public void It_never_goes_below_the_floor()
    {
        var controller = new CongestionController(Ceiling, _now);
        for (int i = 0; i < 50; i++)
        {
            Report(controller, 0.9);
        }

        Assert.Equal(CongestionController.FloorBps, controller.EstimateBps);
    }

    [Fact]
    public void A_round_trip_that_rises_stops_it_growing_and_one_far_above_the_lowest_cuts_it()
    {
        var controller = new CongestionController(Ceiling, _now);
        Lasting(controller, 0.5, rtt: 40);
        long cut = controller.EstimateBps;

        Report(controller, 0.0, rtt: 90); // 50 ms above the lowest, 40: rising, so no growth
        Assert.Equal(cut, controller.EstimateBps);

        Report(controller, 0.0, rtt: 200); // 160 ms above it once: perhaps a busy moment, so it only stops growing
        Assert.Equal(cut, controller.EstimateBps);

        Report(controller, 0.0, rtt: 210); // and again: a queue is building up
        AssertNear(cut * CongestionController.DelayBackOff, controller.EstimateBps);

        long held = controller.EstimateBps;
        Report(controller, 0.0, rtt: 45); // back down: it grows again
        AssertNear(held * 1.08, controller.EstimateBps);
    }

    [Fact]
    public void A_higher_ceiling_lifts_an_estimate_that_was_at_it_but_not_one_that_was_cut()
    {
        var controller = new CongestionController(Ceiling, _now);
        controller.SetCeiling(2 * Ceiling, _now);
        Assert.Equal(2 * Ceiling, controller.EstimateBps); // a second stream: nothing says the network cannot take both
        Assert.False(controller.Reduced);

        Lasting(controller, 0.4);
        long cut = controller.EstimateBps;
        controller.SetCeiling(3 * Ceiling, _now);
        Assert.Equal(cut, controller.EstimateBps);

        controller.SetCeiling(Ceiling / 2, _now);
        Assert.Equal(Ceiling / 2, controller.EstimateBps);
    }

    [Fact]
    public void It_goes_back_to_the_full_streams_only_once_recovered_and_held_and_holds_longer_after_a_relapse()
    {
        var controller = new CongestionController(Ceiling, _now);
        Lasting(controller, 0.4);
        Assert.True(controller.Reduced);

        // It recovers within a few seconds, but the hold (10 s) is not over yet.
        for (int i = 0; i < 5; i++)
        {
            Report(controller, 0.0);
        }

        Assert.Equal(Ceiling, controller.EstimateBps);
        Assert.True(controller.Reduced);

        for (int i = 0; i < 5; i++)
        {
            Report(controller, 0.0);
        }

        Assert.False(controller.Reduced);

        // Too much again soon after: reduced, and now held twice as long.
        Lasting(controller, 0.4);
        Assert.True(controller.Reduced);
        for (int i = 0; i < 19; i++)
        {
            Report(controller, 0.0);
        }

        Assert.True(controller.Reduced);
        Report(controller, 0.0);
        Assert.False(controller.Reduced);
    }

    [Fact]
    public void The_round_trip_comes_from_the_last_sender_report_and_the_delay_since()
    {
        DateTimeOffset sent = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        uint lsr = Ntp32(sent);
        uint delay = 65536 / 4; // the browser held it for a quarter of a second

        double? rtt = WebRtcPeer.RoundTripMs(lsr, delay, sent + TimeSpan.FromMilliseconds(250 + 80));
        Assert.NotNull(rtt);
        Assert.InRange(rtt.Value, 79, 81);

        Assert.Null(WebRtcPeer.RoundTripMs(0, 0, sent)); // no sender report yet
        Assert.Null(WebRtcPeer.RoundTripMs(lsr, delay, sent)); // back before it went: makes no sense
    }

    private static uint Ntp32(DateTimeOffset time) =>
        (uint)((ulong)((time - new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero)).Ticks / (double)TimeSpan.TicksPerSecond * 65536) & 0xFFFFFFFF);

    /// <summary>Within a few bits a second: the estimate is worked out in floating point.</summary>
    private static void AssertNear(double expected, long actual) => Assert.InRange(actual, (long)expected - 2, (long)expected + 2);

    /// <summary>Loss that lasts: as many reports as it takes to cut the estimate, a second apart.</summary>
    private void Lasting(CongestionController controller, double lost, double? rtt = null)
    {
        for (int i = 0; i < CongestionController.ReportsInARow; i++)
        {
            Report(controller, lost, rtt);
        }
    }

    /// <summary>A report a second (unless said otherwise) after the last.</summary>
    private void Report(CongestionController controller, double lost, double? rtt = null, long? after = null)
    {
        _now += after ?? Second;
        controller.OnReport(_now, lost, rtt);
    }
}
