using Capture.Video;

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
        Assert.Equal(RedactionAudio.None, privacy.Audio);

        long before = _clock.Now;
        Redaction pci = privacy.Add(new DesktopRect(0, 0, 100, 100), RedactionKind.Pci);
        Assert.Equal(RedactionAudio.Mute, privacy.Audio);
        Thread.Sleep(20);

        // Another kind that mutes keeps it muted; once none is left, it is not.
        privacy.Add(new DesktopRect(0, 0, 100, 100), RedactionKind.Sensitive);
        privacy.Remove(pci.Id);
        Assert.Equal(RedactionAudio.Mute, privacy.Audio);
        privacy.Update(3, null, RedactionKind.Display);
        Assert.Equal(RedactionAudio.None, privacy.Audio);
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
        privacy.SetFixed([(new DesktopRect(0, 1040, 1920, 40), default)]);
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
        privacy.SetFixed([(new DesktopRect(0, 1400, 2560, 40), default)]);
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

    [Fact]
    public void Only_pci_and_sensitive_redactions_mute_or_garble_the_sound_and_muting_wins()
    {
        var privacy = new Privacy(_clock);
        var area = new DesktopRect(0, 0, 100, 100);
        Assert.Throws<ArgumentException>(() => privacy.Add(area, RedactionKind.Display, audio: RedactionAudio.Garble));
        Assert.Throws<ArgumentException>(() => privacy.Add(area, RedactionKind.Pci, audio: RedactionAudio.None));

        long before = _clock.Now;
        Redaction garbled = privacy.Add(area, RedactionKind.Sensitive, new RedactionLook(RedactionVideo.Blur), RedactionAudio.Garble);
        Assert.Equal(RedactionAudio.Garble, privacy.Audio);
        Thread.Sleep(20);

        // A muting one wins over it while it is there.
        Redaction muted = privacy.Add(area, RedactionKind.Pci);
        Assert.Equal((RedactionAudio.Mute, RedactionAudio.Mute), (muted.Audio, privacy.Audio));
        long mutedAt = _clock.Now;
        Thread.Sleep(20);
        privacy.Remove(muted.Id);
        Assert.Equal(RedactionAudio.Garble, privacy.Audio);
        long unmutedAt = _clock.Now;

        Assert.True(privacy.GarbledDuring(before, mutedAt - 1));
        Assert.True(privacy.MutedDuring(mutedAt - 1, unmutedAt));
        Assert.False(privacy.MutedDuring(before - 1000, before));

        // Made display only, it leaves the sound alone; made pci again, it mutes by default.
        Assert.Equal(RedactionAudio.None, privacy.Update(garbled.Id, null, RedactionKind.Display)!.Audio);
        Assert.Equal(RedactionAudio.None, privacy.Audio);
        Assert.Equal(RedactionAudio.Mute, privacy.Update(garbled.Id, null, RedactionKind.Pci)!.Audio);
        Assert.Equal(RedactionAudio.Garble, privacy.Update(garbled.Id, null, audio: RedactionAudio.Garble)!.Audio);
        Assert.Equal((RedactionVideo.Blank, RedactionColor.White), (privacy.Update(garbled.Id, null, video: RedactionVideo.Blank, color: RedactionColor.White)!.Look.Video, privacy.Screens.Redactions.Single().Color));
    }

    [Fact]
    public void A_redaction_in_the_options_can_say_how_it_looks()
    {
        Assert.Equal(new FixedRedaction(new RedactionPlace(new DesktopRect(0, 1040, 1920, 40), 1), new RedactionLook(RedactionVideo.Blank, RedactionColor.Gray)), FixedRedaction.Parse("1:0,1040,1920,40/gray"));
        Assert.Equal(new FixedRedaction(new RedactionPlace(null, RedactionPlace.AllScreens), new RedactionLook(RedactionVideo.Blur)), FixedRedaction.Parse("all/blur"));
        Assert.Equal(new FixedRedaction(new RedactionPlace(null, 2), default), FixedRedaction.Parse("2"));
        Assert.Throws<FormatException>(() => FixedRedaction.Parse("2/pink"));
    }

    // Two 1920x1080 screens side by side, the second one higher up: screen 2 at (1920,-200).
    private static readonly DisplayInfo[] TwoScreens =
    [
        new(0, @"\\.\DISPLAY1", 0, 0, 1920, 1080, true),
        new(1, @"\\.\DISPLAY2", 1920, -200, 1920, 1080, false),
    ];

    [Fact]
    public void A_place_on_a_screen_is_moved_to_the_desktop_and_cut_to_that_screen()
    {
        Assert.True(new RedactionPlace(new DesktopRect(100, 50, 300, 40), 2).TryResolve(TwoScreens, out DesktopRect area, out _));
        Assert.Equal(new DesktopRect(2020, -150, 300, 40), area);

        // Past its right edge: cut there, not carried onto the next screen.
        Assert.True(new RedactionPlace(new DesktopRect(1800, 0, 400, 40), 1).TryResolve(TwoScreens, out area, out _));
        Assert.Equal(new DesktopRect(1800, 0, 120, 40), area);

        Assert.True(new RedactionPlace(null, 2).TryResolve(TwoScreens, out area, out _));
        Assert.Equal(new DesktopRect(1920, -200, 1920, 1080), area);
    }

    [Fact]
    public void A_place_on_the_desktop_or_every_screen_is_cut_to_all_of_what_is_captured()
    {
        Assert.True(new RedactionPlace(null, RedactionPlace.AllScreens).TryResolve(TwoScreens, out DesktopRect area, out _));
        Assert.Equal(new DesktopRect(0, -200, 3840, 1280), area);

        // Over both screens: kept whole, as one area of the desktop.
        Assert.True(new RedactionPlace(new DesktopRect(1800, 900, 300, 500), null).TryResolve(TwoScreens, out area, out _));
        Assert.Equal(new DesktopRect(1800, 900, 300, 180), area);
    }

    [Fact]
    public void A_place_that_would_hide_nothing_or_names_a_screen_not_captured_is_refused()
    {
        Assert.False(new RedactionPlace(null, 3).TryResolve(TwoScreens, out _, out string? problem));
        Assert.Equal("Screen 3 is not being captured (screens: 1, 2).", problem);

        // Only 2 pixels of it are on screen 1.
        Assert.False(new RedactionPlace(new DesktopRect(1918, 0, 100, 100), 1).TryResolve(TwoScreens, out _, out problem));
        Assert.Contains($"at least {Privacy.MinSize}x{Privacy.MinSize} pixels", problem);

        Assert.False(new RedactionPlace(new DesktopRect(-500, 0, 100, 100), null).TryResolve(TwoScreens, out _, out problem));
        Assert.NotNull(problem);
    }
}
