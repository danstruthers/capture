using Capture.Video;

namespace Capture.Tests;

/// <summary>The blur that keeps nothing, and how blank and blurred redactions look.</summary>
public sealed unsafe class RedactionBlurTests
{
    private const int Width = 640;
    private const int Height = 360;
    private static readonly DesktopRect Screen = new(0, 0, Width, Height);

    private readonly MediaClock _clock = new();

    [Fact]
    public void Text_under_a_blur_is_gone_and_only_block_averages_are_left()
    {
        // Black "text" on white: one-pixel strokes, as small type is.
        byte[] picture = Fill(0xFF);
        for (int y = 100; y < 140; y++)
        {
            for (int x = 100; x < 400; x += 3)
            {
                Set(picture, x, y, 0x00);
            }
        }

        var area = new DesktopRect(96, 96, 320, 64);
        Blur(picture, area, block: 32);

        // Next to each other, pixels differ by a little at most: no stroke is left.
        int sharpest = 0;
        for (int y = area.Top; y < area.Bottom; y++)
        {
            for (int x = area.Left + 1; x < area.Right; x++)
            {
                sharpest = Math.Max(sharpest, Math.Abs(Get(picture, x, y) - Get(picture, x - 1, y)));
            }
        }

        Assert.True(sharpest <= 16, $"a step of {sharpest} between neighbours");
        Assert.Equal(0xFF, Get(picture, 95, 120)); // outside: as it was
    }

    [Fact]
    public void A_small_change_under_a_blur_such_as_one_letter_more_does_not_show()
    {
        byte[] before = Fill(0xFF);
        byte[] after = Fill(0xFF);
        Set(after, 110, 110, 0x00); // one dot of a letter
        Set(after, 111, 110, 0x00);
        var area = new DesktopRect(96, 96, 128, 64);

        Blur(before, area, block: 32);
        Blur(after, area, block: 32);

        Assert.Equal(before, after);
    }

    [Fact]
    public void The_blocks_belong_to_the_picture_so_moving_the_area_shows_nothing_new()
    {
        byte[] picture = Fill(0x80);
        for (int x = 0; x < Width; x++)
        {
            Set(picture, x, 120, (byte)(x * 7)); // detail
        }

        byte[] one = (byte[])picture.Clone();
        byte[] other = (byte[])picture.Clone();
        Blur(one, new DesktopRect(64, 96, 256, 64), block: 32);
        Blur(other, new DesktopRect(65, 96, 255, 64), block: 32);

        // Where both areas are, well inside them, both blurs are made of the same block averages.
        Assert.Equal(Get(one, 200, 120), Get(other, 200, 120));
    }

    [Theory]
    [InlineData("black", 0x00, 0xFF)]
    [InlineData("white", 0xFF, 0x00)]
    [InlineData("gray", 0x80, 0x00)]
    public void A_blank_redaction_is_its_colour_with_text_that_stands_out_against_it(string color, byte fill, byte text)
    {
        var privacy = new Privacy(_clock);
        var mask = new RedactionMask(Screen, [(1, Screen)]);
        privacy.Add(new DesktopRect(100, 100, 300, 120), RedactionKind.Display, RedactionLook.Parse(color));
        mask.Update(privacy.Screens);

        byte[] picture = Fill(0x33);
        Paint(mask, picture);

        Assert.Equal(fill, Get(picture, 110, 110));
        Assert.True(Count(picture, new DesktopRect(100, 100, 300, 120), value => value == text) > 200, "no REDACTED in the text colour");
    }

    [Fact]
    public void A_blurred_redaction_follows_the_picture_under_it_with_white_text_on_a_darker_band()
    {
        var privacy = new Privacy(_clock);
        var mask = new RedactionMask(Screen, [(1, Screen)]);
        privacy.Add(new DesktopRect(100, 100, 300, 120), RedactionKind.Pci, new RedactionLook(RedactionVideo.Blur), RedactionAudio.Garble);
        mask.Update(privacy.Screens);

        byte[] grey = Fill(0x80);
        byte[] light = Fill(0xE0);
        Paint(mask, grey);
        Paint(mask, light);

        // Away from the text the blur of a plain picture is that picture (to the step it is rounded to).
        Assert.Equal(0x80, Get(grey, 105, 104));
        Assert.Equal(0xE0, Get(light, 105, 104));
        Assert.True(Count(grey, new DesktopRect(100, 100, 300, 120), value => value > 0xF0) > 200, "no white REDACTED");
        Assert.True(Count(grey, new DesktopRect(100, 100, 300, 120), value => value < 0x40) > 1000, "no darker band behind the text");
    }

    private static void Blur(byte[] picture, DesktopRect area, int block)
    {
        fixed (byte* p = picture)
        {
            RedactionBlur.Apply(p, Width * 4, area, block);
        }
    }

    private static void Paint(RedactionMask mask, byte[] picture)
    {
        fixed (byte* p = picture)
        {
            mask.Paint(p);
        }
    }

    private static byte[] Fill(byte value)
    {
        byte[] picture = new byte[Width * Height * 4];
        Array.Fill(picture, value);
        return picture;
    }

    private static void Set(byte[] picture, int x, int y, byte value) => picture.AsSpan((y * Width + x) * 4, 3).Fill(value);

    /// <summary>The blue value of a pixel.</summary>
    private static int Get(byte[] picture, int x, int y) => picture[(y * Width + x) * 4];

    private static int Count(byte[] picture, DesktopRect within, Func<int, bool> match)
    {
        int count = 0;
        for (int y = within.Top; y < within.Bottom; y++)
        {
            for (int x = within.Left; x < within.Right; x++)
            {
                if (match(Get(picture, x, y)))
                {
                    count++;
                }
            }
        }

        return count;
    }
}
