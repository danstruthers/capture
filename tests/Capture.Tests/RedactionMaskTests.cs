using Capture.Video;

namespace Capture.Tests;

/// <summary>What a screen stream paints over its pictures: the redactions, and the screens in it paused on their own.</summary>
public sealed unsafe class RedactionMaskTests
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
        byte[] picture = Paint(mask, Right);

        Assert.Equal(0x80, Pixel(picture, Right, 50, 50));    // outside: as it was
        Assert.Equal(0x80, Pixel(picture, Right, 400, 100));  // just right of it
        Assert.Equal(0, Pixel(picture, Right, 110, 110));     // inside, away from the text: black
        Assert.True(WhitePixels(picture, Right, new DesktopRect(100, 100, 300, 120)) > 200, "no REDACTED across it");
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

        byte* pixels = (byte*)card.Pixels;
        Assert.Equal(0x80 * 77 >> 8, pixels[(10 * 1280 + 10) * 4]); // screen 2: its last picture, darkened
        Assert.Equal(0, pixels[(10 * 1280 + 650) * 4]);               // screen 1: its PAUSED box, never the picture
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
        byte* pixels = (byte*)card.Pixels;
        Assert.Equal(0, pixels[(5 * 640 + 100) * 4]);                    // in the redaction: black
        Assert.Equal(0x80 * 77 >> 8, pixels[(300 * 640 + 600) * 4]);     // elsewhere: the picture, darkened

        // A redaction added during the pause makes a new card.
        privacy.Add(new DesktopRect(500, 300, 100, 40), RedactionKind.Pci);
        mask.Update(privacy.Screens);
        Assert.True(card.Show(PauseReason.Manual, source, mask));
        Assert.Equal(0, ((byte*)card.Pixels)[(305 * 640 + 505) * 4]);
    }

    private static byte[] Paint(RedactionMask mask, DesktopRect area)
    {
        byte[] picture = new byte[area.Width * area.Height * 4];
        Array.Fill(picture, (byte)0x80);
        fixed (byte* p = picture)
        {
            mask.Paint(p);
        }

        return picture;
    }

    /// <summary>The blue value of a pixel.</summary>
    private static byte Pixel(byte[] picture, DesktopRect area, int x, int y) => picture[(y * area.Width + x) * 4];

    private static int WhitePixels(byte[] picture, DesktopRect area, DesktopRect within)
    {
        int count = 0;
        for (int y = within.Top; y < within.Bottom; y++)
        {
            for (int x = within.Left; x < within.Right; x++)
            {
                int i = (y * area.Width + x) * 4;
                if (picture[i] > 200 && picture[i + 1] > 200 && picture[i + 2] > 200)
                {
                    count++;
                }
            }
        }

        return count;
    }
}
