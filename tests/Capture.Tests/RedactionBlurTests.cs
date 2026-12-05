using Capture.Video;

namespace Capture.Tests;

/// <summary>The blur that keeps nothing, and how blank and blurred redactions look.</summary>
public sealed class RedactionBlurTests
{
    private static readonly DesktopRect Screen = new(0, 0, TestFrames.Width, TestFrames.Height);

    private readonly MediaClock _clock = new();

    [Fact]
    public void Text_under_a_blur_is_gone_and_only_block_averages_are_left()
    {
        // Black "text" on white: one-pixel strokes, as small type is.
        TestPicture picture = Fill(0xFF);
        for (int y = 100; y < 140; y++)
        {
            for (int x = 100; x < 400; x += 3)
            {
                picture[x, y] = 0x00;
            }
        }

        var area = new DesktopRect(96, 96, 320, 64);
        picture.Blur(area, block: 32);

        // Next to each other, pixels differ by a little at most: no stroke is left.
        int sharpest = 0;
        for (int y = area.Top; y < area.Bottom; y++)
        {
            for (int x = area.Left + 1; x < area.Right; x++)
            {
                sharpest = Math.Max(sharpest, Math.Abs(picture[x, y] - picture[x - 1, y]));
            }
        }

        Assert.True(sharpest <= 16, $"a step of {sharpest} between neighbours");
        Assert.Equal(0xFF, picture[95, 120]); // outside: as it was
    }

    [Fact]
    public void A_small_change_under_a_blur_such_as_one_letter_more_does_not_show()
    {
        TestPicture before = Fill(0xFF);
        TestPicture after = Fill(0xFF);
        after[110, 110] = 0x00; // one dot of a letter
        after[111, 110] = 0x00;
        var area = new DesktopRect(96, 96, 128, 64);

        before.Blur(area, block: 32);
        after.Blur(area, block: 32);

        Assert.Equal(before.Bytes, after.Bytes);
    }

    [Fact]
    public void The_blocks_belong_to_the_picture_so_moving_the_area_shows_nothing_new()
    {
        TestPicture one = Fill(0x80);
        TestPicture other = Fill(0x80);
        foreach (TestPicture picture in new[] { one, other })
        {
            for (int x = 0; x < TestFrames.Width; x++)
            {
                picture[x, 120] = (byte)(x * 7); // detail
            }
        }

        one.Blur(new DesktopRect(64, 96, 256, 64), block: 32);
        other.Blur(new DesktopRect(65, 96, 255, 64), block: 32);

        // Where both areas are, well inside them, both blurs are made of the same block averages.
        Assert.Equal(one[200, 120], other[200, 120]);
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

        TestPicture picture = Fill(0x33);
        picture.Paint(mask);

        Assert.Equal(fill, picture[110, 110]);
        Assert.True(picture.Count(new DesktopRect(100, 100, 300, 120), value => value == text) > 200, "no REDACTED in the text colour");
    }

    [Fact]
    public void A_blurred_redaction_follows_the_picture_under_it_with_white_text_on_a_darker_band()
    {
        var privacy = new Privacy(_clock);
        var mask = new RedactionMask(Screen, [(1, Screen)]);
        privacy.Add(new DesktopRect(100, 100, 300, 120), RedactionKind.Pci, new RedactionLook(RedactionVideo.Blur), RedactionAudio.Garble);
        mask.Update(privacy.Screens);

        TestPicture grey = Fill(0x80);
        TestPicture light = Fill(0xE0);
        grey.Paint(mask);
        light.Paint(mask);

        // Away from the text the blur of a plain picture is that picture (to the step it is rounded to).
        Assert.Equal(0x80, grey[105, 104]);
        Assert.Equal(0xE0, light[105, 104]);
        Assert.True(grey.Count(new DesktopRect(100, 100, 300, 120), value => value > 0xF0) > 200, "no white REDACTED");
        Assert.True(grey.Count(new DesktopRect(100, 100, 300, 120), value => value < 0x40) > 1000, "no darker band behind the text");
    }

    /// <summary>A picture of the test frames' size, all one shade of grey.</summary>
    private static TestPicture Fill(byte value) => new(TestFrames.Width, TestFrames.Height, value);
}
