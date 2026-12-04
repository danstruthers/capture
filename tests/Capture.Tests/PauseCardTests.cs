using System.Runtime.InteropServices;
using Capture.Video;

namespace Capture.Tests;

/// <summary>The picture a stream shows while the recording is paused.</summary>
public sealed unsafe class PauseCardTests
{
    private const int Width = 640;
    private const int Height = 360;

    [Fact]
    public void The_card_is_the_last_picture_darkened_with_the_text_in_white_across_the_middle()
    {
        using var source = new FakeFrameSource(width: Width, height: Height); // mid grey, 0x80
        using var card = new PauseCard(Width, Height);

        Assert.True(card.Show(PauseReason.Pci, source));

        byte* pixels = (byte*)card.Pixels;
        Assert.Equal(0x80 * 77 >> 8, pixels[0]); // a corner: darkened, no text
        Assert.Equal(0, WhitePixels(pixels, rows: 0..(Height / 4)));     // nothing above the text
        Assert.True(WhitePixels(pixels, rows: (Height / 3)..(Height / 2)) > 500, "no PAUSED across the middle");
        Assert.True(WhitePixels(pixels, rows: (Height / 2)..(Height * 2 / 3)) > 50, "no reason beneath it");
    }

    [Fact]
    public void Without_a_picture_yet_the_card_is_black()
    {
        using var source = new FakeFrameSource(width: Width, height: Height) { HasPicture = false };
        using var card = new PauseCard(Width, Height);

        card.Show(PauseReason.Manual, source);

        Assert.Equal(0, ((byte*)card.Pixels)[0]);
    }

    [Fact]
    public void Only_a_new_card_has_to_be_sent_and_after_it_the_picture()
    {
        using var source = new FakeFrameSource(width: Width, height: Height);
        using var card = new PauseCard(Width, Height);

        Assert.False(card.Hide());
        Assert.True(card.Show(PauseReason.Manual, source));
        Assert.False(card.Show(PauseReason.Manual, source));

        // Another reason: the same darkened picture, with other text.
        byte[] manual = Copy(card);
        Assert.True(card.Show(PauseReason.Break, source));
        Assert.Equal(PauseReason.Break, card.Showing);
        Assert.Equal(manual[0], ((byte*)card.Pixels)[0]);
        Assert.NotEqual(manual, Copy(card));

        Assert.True(card.Hide());
        Assert.Null(card.Showing);
    }

    private static int WhitePixels(byte* pixels, Range rows)
    {
        int count = 0;
        (int first, int length) = rows.GetOffsetAndLength(Height);
        for (int y = first; y < first + length; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                byte* p = pixels + ((y * Width) + x) * 4;
                if (p[0] > 200 && p[1] > 200 && p[2] > 200)
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static byte[] Copy(PauseCard card)
    {
        byte[] copy = new byte[Width * Height * 4];
        Marshal.Copy(card.Pixels, copy, 0, copy.Length);
        return copy;
    }
}
