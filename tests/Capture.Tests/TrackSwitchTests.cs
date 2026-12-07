using Capture.Output;

namespace Capture.Tests;

/// <summary>
/// Which of a stream's two encodings a viewer's track carries (<see cref="TrackSwitch"/>): it goes
/// over to the reduced one only at a key frame of it, and back at a key frame of the full one, and
/// never sends a frame of one encoding between frames of the other.
/// </summary>
public sealed class TrackSwitchTests
{
    private const bool Full = false;
    private const bool Reduced = true;
    private static readonly long Frame = TimeSpan.TicksPerSecond / 30;

    private long _now;

    [Fact]
    public void A_track_starts_at_a_key_frame_of_the_full_encoding()
    {
        var track = new TrackSwitch();
        Assert.Equal(TrackFrame.SkipAskCurrent, Offer(track, Full, key: false));
        Assert.Equal(TrackFrame.Skip, Offer(track, Reduced, key: true)); // nobody wants it
        Assert.Equal(TrackFrame.Send, Offer(track, Full, key: true));
        Assert.Equal(TrackFrame.Send, Offer(track, Full, key: false));
        Assert.False(track.Reduced);
    }

    [Fact]
    public void It_switches_to_the_reduced_encoding_only_at_its_key_frame_and_back_on_recovery_only_at_a_full_key_frame()
    {
        var track = new TrackSwitch();
        Offer(track, Full, key: true);

        track.WantsReduced = true;
        Assert.Equal(TrackFrame.Send, Offer(track, Full, key: false)); // the full stream goes on meanwhile
        Assert.Equal(TrackFrame.SkipAskOther, Offer(track, Reduced, key: false)); // a key frame of it is asked for
        Assert.Equal(TrackFrame.Send, Offer(track, Full, key: false));
        Assert.Equal(TrackFrame.Switch, Offer(track, Reduced, key: true));
        Assert.True(track.Reduced);

        // From here only the reduced frames go out.
        Assert.Equal(TrackFrame.Skip, Offer(track, Full, key: false));
        Assert.Equal(TrackFrame.Skip, Offer(track, Full, key: true));
        Assert.Equal(TrackFrame.Send, Offer(track, Reduced, key: false));

        // Recovered: back at the full encoding's next key frame.
        track.WantsReduced = false;
        Assert.Equal(TrackFrame.Send, Offer(track, Reduced, key: false));
        Assert.Equal(TrackFrame.SkipAskOther, Offer(track, Full, key: false));
        Assert.Equal(TrackFrame.Switch, Offer(track, Full, key: true));
        Assert.False(track.Reduced);
        Assert.Equal(TrackFrame.Skip, Offer(track, Reduced, key: false));
    }

    [Fact]
    public void A_track_that_waits_for_a_key_frame_takes_one_of_the_encoding_wanted()
    {
        var track = new TrackSwitch();
        Offer(track, Full, key: true);
        track.WantsReduced = true;
        track.WaitingForKeyFrame = true; // a frame was dropped

        Assert.Equal(TrackFrame.SkipAskCurrent, Offer(track, Full, key: false));
        Assert.Equal(TrackFrame.Switch, Offer(track, Reduced, key: true));
        Assert.False(track.WaitingForKeyFrame);
    }

    [Fact]
    public void When_the_live_encoder_no_longer_runs_the_track_goes_back_to_the_full_one_at_its_key_frame()
    {
        var track = new TrackSwitch { WantsReduced = true };
        Offer(track, Reduced, key: true);
        Assert.True(track.Reduced);

        // The live encoder pauses while a new one is set up for another bit rate: the track waits for it.
        _now += TrackSwitch.StaleAfter.Ticks / 2;
        Assert.Equal(TrackFrame.Skip, Offer(track, Full, key: true));

        // It stopped (or failed): the track goes over at the next full key frame, though reduced is still wanted.
        Assert.Equal(TrackFrame.SkipAskOther, Offer(track, Full, key: false, liveRunning: false));
        Assert.Equal(TrackFrame.Switch, Offer(track, Full, key: true, liveRunning: false));
        Assert.False(track.Reduced);
    }

    [Fact]
    public void When_the_encoding_carried_hangs_for_long_the_track_goes_over_to_the_other()
    {
        var track = new TrackSwitch { WantsReduced = true };
        Offer(track, Reduced, key: true);

        // The live encoder runs, but nothing comes of it.
        _now += TrackSwitch.StaleAfter.Ticks;
        Assert.Equal(TrackFrame.Switch, Offer(track, Full, key: true));
        Assert.False(track.Reduced);
    }

    private TrackFrame Offer(TrackSwitch track, bool reduced, bool key, bool liveRunning = true)
    {
        _now += Frame;
        return track.Offer(_now, reduced, key, liveRunning);
    }
}
