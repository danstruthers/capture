using Capture.Video;

namespace Capture.Tests;

/// <summary>What a screen stream paints over its pictures: the redactions, and the screens in it paused on their own.</summary>
public sealed class RedactionMaskTests
{
    // Two 640x360 screens side by side, the second one left of the first, as one desktop stream.
    private static readonly DesktopRect Left = new(-640, 0, 640, 360);
    private static readonly DesktopRect Right = new(0, 0, 640, 360);
    private static readonly DesktopRect Desktop = new(-640, 0, 1280, 360);

    private readonly MediaClock _clock = new();

    [Fact]
    public void A_redaction_is_a_black_box_with_REDACTED_across_it_and_the_rest_is_left_alone()
    {
        var privacy = new Privacy(_clock);
        var mask = new RedactionMask(Right, [(1, Right)]);
        privacy.Add(new DesktopRect(100, 100, 300, 120), RedactionKind.Pci);

        Assert.True(mask.Update(privacy.Screens));
        var picture = new TestPicture(Right.Width, Right.Height, fill: 0x80);
        picture.Paint(mask);

        Assert.Equal(0x80, picture[50, 50]);    // outside: as it was
        Assert.Equal(0x80, picture[400, 100]);  // just right of it
        Assert.Equal(0, picture[110, 110]);     // inside, away from the text: black
        Assert.True(picture.WhitePixels(new DesktopRect(100, 100, 300, 120)) > 200, "no REDACTED across it");
        Assert.Equal(("REDACTED", "PCI"), (mask.Boxes.Single().Title, mask.Boxes.Single().Detail));
    }

    [Fact]
    public void A_redaction_over_two_screens_is_a_box_on_each_and_one_elsewhere_changes_nothing()
    {
        var privacy = new Privacy(_clock);
        var left = new RedactionMask(Left, [(2, Left)]);
        var right = new RedactionMask(Right, [(1, Right)]);
        privacy.Add(new DesktopRect(-100, 10, 200, 50), RedactionKind.Display);

        Assert.True(left.Update(privacy.Screens));
        Assert.True(right.Update(privacy.Screens));
        Assert.Equal(new DesktopRect(540, 10, 100, 50), left.Boxes.Single().Rect);
        Assert.Equal(new DesktopRect(0, 10, 100, 50), right.Boxes.Single().Rect);
        Assert.Null(right.Boxes.Single().Detail); // display only: just REDACTED

        // A redaction on the left screen only: the right one's pictures need not be sent again.
        privacy.Add(new DesktopRect(-600, 200, 50, 50), RedactionKind.Pci);
        Assert.True(left.Update(privacy.Screens));
        Assert.False(right.Update(privacy.Screens));
        int version = right.Version;
        Assert.False(right.Update(privacy.Screens));
        Assert.Equal(version, right.Version);
    }

    [Fact]
    public void A_screen_paused_on_its_own_is_covered_in_a_desktop_stream_and_a_stream_of_paused_screens_is_paused()
    {
        var privacy = new Privacy(_clock);
        var desktop = new RedactionMask(Desktop, [(2, Left), (1, Right)]);
        var right = new RedactionMask(Right, [(1, Right)]);

        privacy.PauseScreen(1, PauseReason.Pci);
        Assert.True(desktop.Update(privacy.Screens));
        Assert.Null(desktop.PausedFor(privacy.Screens)); // screen 2 is still shown
        Assert.Equal(new MaskBox(new DesktopRect(640, 0, 640, 360), "PAUSED", "PCI", default), desktop.Boxes.Single());

        // Screen 1's own stream shows the PAUSED card instead, so it paints no box.
        right.Update(privacy.Screens);
        Assert.Equal(PauseReason.Pci, right.PausedFor(privacy.Screens));
        Assert.True(right.IsEmpty);

        privacy.PauseScreen(2, PauseReason.Break);
        desktop.Update(privacy.Screens);
        Assert.Equal(PauseReason.Break, desktop.PausedFor(privacy.Screens)); // the first screen's reason

        // The stream shows the PAUSED card now. Screen 1 was read during its pause (covered in
        // every copy), so it stays covered on the card; screen 2 shows its last picture.
        Assert.Equal(new MaskBox(new DesktopRect(640, 0, 640, 360), "PAUSED", "PCI", default), desktop.Boxes.Single());
    }

    [Fact]
    public void Screens_paused_at_the_same_moment_show_their_last_pictures_on_the_card()
    {
        var privacy = new Privacy(_clock);
        var desktop = new RedactionMask(Desktop, [(2, Left), (1, Right)]);
        desktop.Update(privacy.Screens);

        // Both paused before the stream read another picture.
        privacy.PauseScreen(1, PauseReason.Privacy);
        privacy.PauseScreen(2, PauseReason.Privacy);
        desktop.Update(privacy.Screens);

        Assert.Equal(PauseReason.Privacy, desktop.PausedFor(privacy.Screens));
        Assert.True(desktop.IsEmpty);
    }

    [Fact]
    public void The_PAUSED_card_never_shows_a_screen_read_during_its_own_pause()
    {
        var privacy = new Privacy(_clock);
        var desktop = new RedactionMask(Desktop, [(2, Left), (1, Right)]);
        using var source = new FakeFrameSource(width: 1280, height: 360); // mid grey: what both screens showed
        using var card = new PauseCard(1280, 360);

        // Screen 1 (the right half) is paused on its own; the stream goes on reading both screens.
        privacy.PauseScreen(1, PauseReason.Pci);
        desktop.Update(privacy.Screens);

        // Then screen 2 as well: the whole stream pauses, and the card is made from the last picture.
        privacy.PauseScreen(2, PauseReason.Break);
        desktop.Update(privacy.Screens);
        card.Show(desktop.PausedFor(privacy.Screens)!.Value, source, desktop);

        TestPicture shown = Shown(card, Desktop);
        Assert.Equal(0x80 * 77 >> 8, shown[10, 10]); // screen 2: its last picture, darkened
        Assert.Equal(0, shown[650, 10]);              // screen 1: its PAUSED box, never the picture
    }

    [Fact]
    public void The_PAUSED_card_never_shows_what_is_redacted()
    {
        var privacy = new Privacy(_clock);
        var mask = new RedactionMask(Right, [(1, Right)]);
        using var source = new FakeFrameSource(width: 640, height: 360); // mid grey
        using var card = new PauseCard(640, 360);
        privacy.Add(new DesktopRect(0, 0, 200, 40), RedactionKind.Pci);
        mask.Update(privacy.Screens);

        card.Show(PauseReason.Manual, source, mask);
        TestPicture shown = Shown(card, Right);
        Assert.Equal(0, shown[100, 5]);                 // in the redaction: black
        Assert.Equal(0x80 * 77 >> 8, shown[600, 300]);  // elsewhere: the picture, darkened

        // A redaction added during the pause makes a new card.
        privacy.Add(new DesktopRect(500, 300, 100, 40), RedactionKind.Pci);
        mask.Update(privacy.Screens);
        Assert.True(card.Show(PauseReason.Manual, source, mask));
        Assert.Equal(0, Shown(card, Right)[505, 305]);
    }


    [Fact]
    public void A_regions_boxes_are_where_the_redactions_are_in_it_and_a_paused_screen_covers_its_part()
    {
        // A region across both screens: from 300 pixels into screen 2 to 200 pixels into screen 1.
        var privacy = new Privacy(_clock);
        var region = CaptureArea.ForRegion(new RedactionPlace(new DesktopRect(-340, 100, 540, 200), null), [Display(1, Right), Display(2, Left)]);
        var mask = RedactionMask.For(region, region.Width, region.Height);
        privacy.Add(new DesktopRect(-40, 150, 80, 50), RedactionKind.Display);
        privacy.PauseScreen(2, PauseReason.Break);

        Assert.True(mask.Update(privacy.Screens));
        Assert.Null(mask.PausedFor(privacy.Screens)); // screen 1 is still shown
        Assert.Equal(
            [new DesktopRect(300, 50, 80, 50), new DesktopRect(0, 0, 340, 200)],
            mask.Boxes.Select(box => box.Rect));
        Assert.Equal([RedactionMask.Title, PauseCard.Title], mask.Boxes.Select(box => box.Title));
    }

    [Fact]
    public void On_a_windows_stream_the_boxes_follow_the_window_and_its_scale()
    {
        var privacy = new Privacy(_clock);
        var mask = new RedactionMask(320, 180, view: null, [(1, Right)]);
        privacy.Add(new DesktopRect(200, 100, 40, 20), RedactionKind.Display);

        Assert.False(mask.Update(privacy.Screens)); // no window shown yet: nothing to cover
        Assert.True(mask.IsEmpty);

        // The window at its own size, then moved, then twice as large (shown at half size), then
        // half as large (shown at its own size in the middle).
        Assert.True(mask.Place(DesktopView.OneToOne(new DesktopRect(100, 50, 320, 180))));
        Assert.Equal(new DesktopRect(100, 50, 40, 20), mask.Boxes.Single().Rect);

        Assert.True(mask.Place(DesktopView.OneToOne(new DesktopRect(150, 50, 320, 180))));
        Assert.Equal(new DesktopRect(50, 50, 40, 20), mask.Boxes.Single().Rect);
        Assert.False(mask.Place(DesktopView.OneToOne(new DesktopRect(150, 50, 320, 180)))); // still there

        Assert.True(mask.Place(DesktopView.FitWithin(new DesktopRect(0, 0, 640, 360), 320, 180)));
        Assert.Equal(new DesktopRect(100, 50, 20, 10), mask.Boxes.Single().Rect);

        Assert.True(mask.Place(DesktopView.FitWithin(new DesktopRect(180, 90, 160, 90), 320, 180)));
        Assert.Equal(new DesktopRect(80 + 20, 45 + 10, 40, 20), mask.Boxes.Single().Rect);

        // No window: no boxes, as the picture shows none of the desktop.
        Assert.True(mask.Place(null));
        Assert.True(mask.IsEmpty);
    }

    [Fact]
    public void On_a_windows_own_picture_redactions_and_paused_screens_cover_the_part_of_the_window_over_them()
    {
        // As for the screen where the window is: the window's own picture is placed where the window is.
        var privacy = new Privacy(_clock);
        var mask = new RedactionMask(320, 180, view: null, [(2, Left), (1, Right)]);
        privacy.Add(new DesktopRect(200, 100, 40, 20), RedactionKind.Display);
        Assert.False(mask.Update(privacy.Screens)); // no window shown yet
        Assert.True(mask.Place(OwnPicture(DesktopView.OneToOne(new DesktopRect(100, 50, 320, 180)), window: 7)));
        Assert.Equal(new DesktopRect(100, 50, 40, 20), mask.Boxes.Single().Rect);

        // Twice as large, shown at half size: half as large a box, every pixel that takes from it.
        Assert.True(mask.Place(OwnPicture(DesktopView.FitWithin(new DesktopRect(0, 0, 640, 360), 320, 180), window: 7)));
        Assert.Equal(new DesktopRect(100, 50, 20, 10), mask.Boxes.Single().Rect);

        // Across both screens, the left one paused: its part of the window is covered, over the redaction.
        privacy.PauseScreen(2, PauseReason.Break);
        Assert.True(mask.Update(privacy.Screens, OwnPicture(DesktopView.OneToOne(new DesktopRect(-100, 50, 320, 180)), window: 7)));
        Assert.Null(mask.PausedFor(privacy.Screens));
        Assert.Equal(
            [(new DesktopRect(300, 50, 20, 20), RedactionMask.Title), (new DesktopRect(0, 0, 100, 180), PauseCard.Title)],
            mask.Boxes.Select(box => (box.Rect, box.Title)));
    }

    [Fact]
    public void On_a_windows_own_picture_a_privacy_rule_covers_all_of_that_window_and_another_window_where_it_is()
    {
        var privacy = new Privacy(_clock);
        PrivacyRule rule = PrivacyRule.Parse("redact:pci; window=*Bank*");
        privacy.SetRuled(
        [
            new RuleRedaction(rule, 7, "Bank - Notepad", new DesktopRect(100, 50, 200, 100)),
            new RuleRedaction(rule, 8, "Bank statement", new DesktopRect(150, 60, 100, 100)),
        ]);
        var mask = new RedactionMask(320, 180, view: null, [(1, Right)]);

        // The screen where window 7 is: both rules' boxes, where their windows are, whichever is in front.
        Assert.True(mask.Update(privacy.Screens, DesktopView.OneToOne(new DesktopRect(100, 50, 320, 180))));
        Assert.Equal([new DesktopRect(0, 0, 200, 100), new DesktopRect(50, 10, 100, 100)], mask.Boxes.Select(box => box.Rect));

        // Window 7's own picture, partly off the screens: all of it is covered, wherever its rule's
        // box was last put (it is cut to the screens, and follows the window a little behind).
        // Window 8's box stays where window 8 is, as on the screens: Windows 10 puts a dialog the
        // window owns in its picture while the dialog lies within it.
        DesktopView seven = OwnPicture(DesktopView.FitWithin(new DesktopRect(-50, 50, 220, 120), 320, 180), window: 7);
        Assert.True(mask.Place(seven));
        Assert.Equal([seven.Picture, new DesktopRect(250, 40, 20, 100)], mask.Boxes.Select(box => box.Rect));
        Assert.Equal("PCI", mask.Boxes.First().Detail);

        // Another window's own picture where both are: each rule's box where its window is.
        Assert.True(mask.Place(OwnPicture(DesktopView.OneToOne(new DesktopRect(100, 50, 320, 180)), window: 9)));
        Assert.Equal([new DesktopRect(0, 0, 200, 100), new DesktopRect(50, 10, 100, 100)], mask.Boxes.Select(box => box.Rect));
    }

    [Fact]
    public void A_box_that_only_moves_is_not_drawn_again()
    {
        var privacy = new Privacy(_clock);
        var mask = new RedactionMask(640, 360, DesktopView.OneToOne(Right), [(1, Right)]);
        privacy.Add(new DesktopRect(100, 100, 200, 80), RedactionKind.Pci);
        mask.Update(privacy.Screens);
        var before = new TestPicture(640, 360, fill: 0x80);
        before.Paint(mask);

        mask.Place(DesktopView.OneToOne(Right with { Left = 50 }));
        var after = new TestPicture(640, 360, fill: 0x80);
        after.Paint(mask);

        // The same box, 50 pixels further left.
        Assert.Equal(new DesktopRect(50, 100, 200, 80), mask.Boxes.Single().Rect);
        Assert.Equal(before.WhitePixels(new DesktopRect(100, 100, 200, 80)), after.WhitePixels(new DesktopRect(50, 100, 200, 80)));
        Assert.Equal(0x80, after[260, 150]);
    }

    /// <summary>The view of a window's own picture (--window-source window) placed as <paramref name="view"/> is.</summary>
    private static DesktopView OwnPicture(DesktopView view, nint window) => view with { Window = window };

    private static DisplayInfo Display(int number, DesktopRect rect) => new(number - 1, $@"\.\DISPLAY{number}", rect.Left, rect.Top, rect.Width, rect.Height, number == 1);
    /// <summary>A copy of what the card shows, for a stream of the area's size.</summary>
    private static TestPicture Shown(PauseCard card, DesktopRect area) => TestPicture.Copy(card.Pixels, area.Width, area.Height);
}
