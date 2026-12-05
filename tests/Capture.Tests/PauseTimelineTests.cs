namespace Capture.Tests;

/// <summary>When the recording was paused, and why, as the streams and the audio ask about it.</summary>
public sealed class PauseTimelineTests
{
    private readonly ManualClock _clock = new();

    [Fact]
    public void A_pause_covers_the_time_from_its_start_up_to_its_end()
    {
        PauseTimeline pauses = NewTimeline();
        _clock.Ticks = 1000;
        pauses.Begin(PauseReason.Pci);
        Assert.Equal(PauseReason.Pci, pauses.Current);
        _clock.Ticks = 3000;
        pauses.End();

        Assert.Null(pauses.Current);
        Assert.Null(pauses.At(999));
        Assert.Equal(PauseReason.Pci, pauses.At(1000));
        Assert.Equal(PauseReason.Pci, pauses.At(2999));
        Assert.Null(pauses.At(3000));
    }

    [Fact]
    public void Audio_mixed_after_the_pause_ended_still_finds_it()
    {
        PauseTimeline pauses = NewTimeline();
        _clock.Ticks = 1000;
        pauses.Begin(PauseReason.Privacy);
        _clock.Ticks = 2000;
        pauses.End();
        _clock.Ticks = 2500; // the mixer is behind real time

        Assert.True(pauses.Overlaps(980, 1000 + 1)); // a frame that runs into it
        Assert.True(pauses.Overlaps(1990, 2010));    // and one that runs out of it
        Assert.False(pauses.Overlaps(960, 980 + 20)); // ends just as the pause begins
        Assert.False(pauses.Overlaps(2000, 2020));
    }

    [Fact]
    public void A_pause_for_another_reason_takes_over_where_the_first_ends()
    {
        PauseTimeline pauses = NewTimeline();
        _clock.Ticks = 1000;
        pauses.Begin(PauseReason.Manual);
        _clock.Ticks = 2000;
        pauses.Begin(PauseReason.Pci);

        Assert.Equal(PauseReason.Manual, pauses.At(1999));
        Assert.Equal(PauseReason.Pci, pauses.At(2000));
        Assert.Equal(PauseReason.Pci, pauses.Current);
    }

    [Fact]
    public void Ending_when_not_paused_changes_nothing()
    {
        PauseTimeline pauses = NewTimeline();
        pauses.End();
        Assert.Null(pauses.Current);
        Assert.False(pauses.Overlaps(long.MinValue, long.MaxValue));
    }

    [Fact]
    public void The_reasons_have_the_names_the_card_shows()
    {
        Assert.Equal(["Manual", "PCI", "Privacy", "Break"], Enum.GetValues<PauseReason>().Select(reason => reason.Label()));
    }

    private PauseTimeline NewTimeline() => new(_clock.Media);
}
