namespace Capture.Tests;

/// <summary>What is kept out of the capture apart from pausing the recording: redactions, and screens, camera and audio paused on their own.</summary>
public sealed class PrivacyTests
{
    private readonly MediaClock _clock = new();

    [Fact]
    public void There_can_be_any_number_of_redactions_each_with_an_id_never_used_again()
    {
        var privacy = new Privacy(_clock);
        Redaction[] added = [.. Enumerable.Range(0, 200).Select(i => privacy.Add(new DesktopRect(i, i, 10, 10), RedactionKind.Display))];

        Assert.Equal(200, privacy.Screens.Redactions.Count);
        Assert.Equal(Enumerable.Range(1, 200), added.Select(redaction => redaction.Id));

        Assert.True(privacy.Remove(200));
        Assert.Equal(201, privacy.Add(new DesktopRect(0, 0, 10, 10), RedactionKind.Display).Id);
        Assert.False(privacy.Remove(200));
    }

    [Fact]
    public void Only_redactions_of_card_details_or_other_sensitive_data_mute_the_sound()
    {
        var privacy = new Privacy(_clock);
        Redaction display = privacy.Add(new DesktopRect(0, 0, 100, 100), RedactionKind.Display);
        Assert.False(privacy.MutingAudio);

        long before = _clock.Now;
        Redaction pci = privacy.Add(new DesktopRect(0, 0, 100, 100), RedactionKind.Pci);
        Assert.True(privacy.MutingAudio);
        Thread.Sleep(20);

        // Another kind that mutes keeps it muted; once none is left, it is not.
        privacy.Add(new DesktopRect(0, 0, 100, 100), RedactionKind.Sensitive);
        privacy.Remove(pci.Id);
        Assert.True(privacy.MutingAudio);
        privacy.Update(3, null, RedactionKind.Display);
        Assert.False(privacy.MutingAudio);
        long after = _clock.Now;

        Assert.False(privacy.MutedDuring(before - 1000, before));
        Assert.True(privacy.MutedDuring(before, after));
        Assert.False(privacy.MutedDuring(after + 1, after + 1000));
        Assert.Contains(privacy.Screens.Redactions, redaction => redaction.Id == display.Id);
    }

    [Fact]
    public void A_redaction_set_in_the_options_stays_and_cannot_be_changed()
    {
        var privacy = new Privacy(_clock);
        privacy.SetFixed([new DesktopRect(0, 1040, 1920, 40)]);
        Redaction mine = privacy.Add(new DesktopRect(10, 10, 50, 50), RedactionKind.Pci);
        Redaction always = privacy.Screens.Redactions[0];

        Assert.True(always.Fixed);
        Assert.Equal(RedactionKind.Display, always.Kind);
        Assert.Throws<InvalidOperationException>(() => privacy.Remove(always.Id));
        Assert.Throws<InvalidOperationException>(() => privacy.Update(always.Id, new DesktopRect(0, 0, 10, 10), null));

        Assert.Equal(1, privacy.Clear());
        Assert.Equal([always], privacy.Screens.Redactions);
        Assert.False(privacy.Remove(mine.Id));

        // When the screens change it moves, and keeps its id.
        privacy.SetFixed([new DesktopRect(0, 1400, 2560, 40)]);
        Assert.Equal((always.Id, 1400), (privacy.Screens.Redactions[0].Id, privacy.Screens.Redactions[0].Top));
    }

    [Fact]
    public void Every_change_to_what_the_screens_show_is_a_new_version()
    {
        var privacy = new Privacy(_clock);
        int version = privacy.Screens.Version;

        privacy.PauseScreen(2, PauseReason.Pci);
        Assert.Equal(PauseReason.Pci, privacy.Screens.PausedFor(2));
        Assert.True(privacy.Screens.Version > version);
        version = privacy.Screens.Version;

        privacy.PauseScreen(2, PauseReason.Pci);
        Assert.Equal(version, privacy.Screens.Version); // no change

        privacy.PauseScreen(2, null);
        Assert.Null(privacy.Screens.PausedFor(2));
        Assert.True(privacy.Screens.Version > version);
    }

    [Fact]
    public void A_redaction_is_too_small_below_four_pixels_each_way()
    {
        var privacy = new Privacy(_clock);
        Assert.Throws<ArgumentOutOfRangeException>(() => privacy.Add(new DesktopRect(0, 0, 3, 100), RedactionKind.Pci));
        Assert.Throws<ArgumentOutOfRangeException>(() => privacy.Add(new DesktopRect(0, 0, 100, 3), RedactionKind.Pci));
        privacy.Add(new DesktopRect(0, 0, 4, 4), RedactionKind.Pci);
    }

    [Theory]
    [InlineData("0,1040,1920,40", null, 0, 1040, 1920, 40)]
    [InlineData("-1920, 0, 100, 50", null, -1920, 0, 100, 50)]
    [InlineData("2:10,20,30,40", 2, 10, 20, 30, 40)]
    public void A_place_is_an_area_on_the_desktop_or_on_a_screen(string text, int? screen, int left, int top, int width, int height)
    {
        Assert.Equal(new RedactionPlace(new DesktopRect(left, top, width, height), screen), RedactionPlace.Parse(text));
    }

    [Fact]
    public void A_place_can_be_a_whole_screen_and_nothing_else_is_taken()
    {
        Assert.Equal(new RedactionPlace(null, 3), RedactionPlace.Parse("3"));
        string[] wrong = ["", "0", "1,2,3", "1:2:0,0,1,1", "0,0,0,10", "a,b,c,d", "1:", "x:0,0,1,1"];
        Assert.All(wrong, text => Assert.Throws<FormatException>(() => RedactionPlace.Parse(text)));
    }
}
