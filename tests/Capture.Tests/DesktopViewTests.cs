using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// Where a part of the desktop is in a stream's picture (<see cref="DesktopView"/>), and the
/// scaling that puts it there (<see cref="PictureScaler"/>): a window shown at its own size or
/// scaled down to fit its stream, each pixel the average of exactly what it covers, and what a
/// redaction over it covers.
/// </summary>
public sealed unsafe class DesktopViewTests
{
    // The colours of the privacy test: the redacted area, the rest of the part shown, and what is beside it.
    private static readonly byte[] SecretColour = [0xFF, 0x00, 0x7F, 0xFF];
    private static readonly byte[] RestColour = [0x40, 0x80, 0xC0, 0xFF];
    private static readonly byte[] BesideColour = [0x00, 0xFF, 0x11, 0xFF];

    [Fact]
    public void A_part_of_the_desktop_of_the_pictures_shape_fills_it()
    {
        DesktopView view = DesktopView.Fit(new DesktopRect(100, 50, 800, 450), 1600, 900);

        Assert.Equal(new DesktopRect(0, 0, 1600, 900), view.Picture);
        Assert.False(view.IsOneToOne);
        Assert.True(DesktopView.Fit(new DesktopRect(100, 50, 800, 450), 800, 450).IsOneToOne);
    }

    [Fact]
    public void A_part_of_another_shape_is_letterboxed_in_the_middle()
    {
        // A tall window in a wide stream: bars left and right.
        Assert.Equal(new DesktopRect(240, 0, 160, 360), DesktopView.Fit(new DesktopRect(0, 0, 400, 900), 640, 360).Picture);

        // A wide one: bars above and below.
        Assert.Equal(new DesktopRect(0, 140, 640, 80), DesktopView.Fit(new DesktopRect(-500, 0, 1600, 200), 640, 360).Picture);
    }

    [Fact]
    public void Within_a_picture_a_part_that_fits_is_shown_at_its_own_size_and_only_a_larger_one_is_scaled_down()
    {
        // Smaller both ways: pixel for pixel in the middle, never enlarged.
        DesktopView smaller = DesktopView.FitWithin(new DesktopRect(100, 50, 301, 99), 640, 360);
        Assert.Equal(new DesktopRect(169, 130, 301, 99), smaller.Picture);
        Assert.True(smaller.IsOneToOne);

        // Exactly the picture's size: all of it. Narrower but as tall: the full height.
        Assert.Equal(new DesktopRect(0, 0, 640, 360), DesktopView.FitWithin(new DesktopRect(5, 5, 640, 360), 640, 360).Picture);
        Assert.Equal(new DesktopRect(170, 0, 300, 360), DesktopView.FitWithin(new DesktopRect(5, 5, 300, 360), 640, 360).Picture);

        // Larger either way: scaled down to fit, keeping its shape, as Fit does.
        Assert.Equal(DesktopView.Fit(new DesktopRect(0, 0, 1000, 600), 640, 360), DesktopView.FitWithin(new DesktopRect(0, 0, 1000, 600), 640, 360));
        Assert.Equal(new DesktopRect(220, 0, 200, 360), DesktopView.FitWithin(new DesktopRect(0, 0, 400, 720), 640, 360).Picture);  // only taller
        Assert.Equal(new DesktopRect(0, 170, 640, 20), DesktopView.FitWithin(new DesktopRect(0, 0, 1280, 40), 640, 360).Picture);   // only wider
        Assert.Equal(new DesktopRect(0, 1, 640, 358), DesktopView.FitWithin(new DesktopRect(0, 0, 641, 359), 640, 360).Picture);   // a pixel too wide
    }

    [Fact]
    public void A_part_shown_at_its_own_size_is_its_pixels_byte_for_byte_and_a_redaction_covers_exactly_them()
    {
        var desktop = new TestPicture(500, 300);
        TestGpu.Noise(500, 300, seed: 7, alpha: 0x5A).CopyTo(desktop.Bytes, 0);
        var shown = new DesktopRect(123, 45, 301, 99);
        DesktopView view = DesktopView.FitWithin(shown, 640, 360);
        var picture = new TestPicture(640, 360, fill: 0x33);
        Scale(desktop, shown, picture, view.Picture);

        for (int y = 0; y < picture.Height; y++)
        {
            for (int x = 0; x < picture.Width; x++)
            {
                bool inside = x >= view.Picture.Left && x < view.Picture.Right && y >= view.Picture.Top && y < view.Picture.Bottom;
                ReadOnlySpan<byte> expected = inside
                    ? desktop.Bytes.AsSpan((((y - view.Picture.Top + shown.Top) * desktop.Width) + x - view.Picture.Left + shown.Left) * 4, 4)
                    : [0x33, 0x33, 0x33, 0x33]; // beside it the picture is left alone
                Assert.True(expected.SequenceEqual(picture.Bytes.AsSpan(((y * picture.Width) + x) * 4, 4)), $"({x}, {y}) is not the desktop's pixel");
            }
        }

        // A redaction is placed on exactly the pixels it covered, moved; cut where the part shown ends.
        Assert.Equal(new DesktopRect(169 + 10, 130 + 20, 30, 40), view.ToPicture(new DesktopRect(133, 65, 30, 40)));
        Assert.Equal(new DesktopRect(169, 130, 7, 99), view.ToPicture(new DesktopRect(100, 0, 30, 300)));
    }

    [Fact]
    public void One_to_one_a_desktop_rectangle_is_moved_into_the_picture_and_cut_to_it()
    {
        DesktopView view = DesktopView.OneToOne(new DesktopRect(100, 200, 640, 360));

        Assert.Equal(new DesktopRect(0, 0, 50, 60), view.ToPicture(new DesktopRect(100, 200, 50, 60)));
        Assert.Equal(new DesktopRect(600, 0, 40, 10), view.ToPicture(new DesktopRect(700, 190, 100, 20))); // cut at the edges
        Assert.Null(view.ToPicture(new DesktopRect(0, 0, 100, 200)));                                      // beside it: nothing
    }

    [Fact]
    public void Scaled_a_desktop_rectangle_covers_every_pixel_that_shows_any_of_it()
    {
        // A 1000x600 window in a 640x360 stream: scaled by 0.6, with bars 20 pixels wide left and right.
        DesktopView view = DesktopView.Fit(new DesktopRect(1000, 0, 1000, 600), 640, 360);
        Assert.Equal(new DesktopRect(20, 0, 600, 360), view.Picture);

        // Columns 10 to 20 of the window are 6 to 12.6 of the picture's, rows 5 to 5 are 3 to 3.6: rounded outward.
        Assert.Equal(new DesktopRect(20 + 6, 3, 7, 1), view.ToPicture(new DesktopRect(1010, 5, 11, 1)));
    }

    [Theory]
    [InlineData(1000, 600, 640, 360)]  // smaller
    [InlineData(300, 200, 640, 360)]   // larger
    [InlineData(1001, 333, 640, 360)]  // odd ratios
    [InlineData(640, 1000, 640, 360)]  // tall: letterboxed
    public void A_scaled_picture_shows_a_redacted_area_only_inside_where_the_redaction_is_placed(int shownWidth, int shownHeight, int width, int height)
    {
        // The desktop is black but for a white rectangle; after scaling, every pixel with any white
        // in it has to be inside the box a redaction over that rectangle is painted as.
        var secret = new DesktopRect(37, 21, 53, 29);
        var desktop = new TestPicture(shownWidth, shownHeight);
        for (int y = secret.Top; y < secret.Bottom; y++)
        {
            for (int x = secret.Left; x < secret.Right; x++)
            {
                desktop[x, y] = 0xFF;
            }
        }

        DesktopView view = DesktopView.Fit(new DesktopRect(0, 0, shownWidth, shownHeight), width, height);
        var picture = new TestPicture(width, height);
        Scale(desktop, view.Shown, picture, view.Picture);

        DesktopRect box = view.ToPicture(secret)!.Value;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool inside = x >= box.Left && x < box.Right && y >= box.Top && y < box.Bottom;
                Assert.True(inside || picture[x, y] == 0, $"({x}, {y}) shows the secret outside its box {box}");
            }
        }

        Assert.True(picture[box.Left + (box.Width / 2), box.Top + (box.Height / 2)] > 0xC0, "the secret is not where its box is");
    }

    [Fact]
    public void Scaling_down_averages_the_pixels_each_one_covers()
    {
        var source = new TestPicture(4, 2);
        source[0, 0] = 0xFF;
        source[1, 1] = 0xFF;   // half of the first 2x2 block is white
        source[2, 0] = 0x40;
        source[3, 0] = 0x40;
        source[2, 1] = 0x40;
        source[3, 1] = 0x40;

        var target = new TestPicture(2, 1);
        Scale(source, new DesktopRect(0, 0, 4, 2), target, new DesktopRect(0, 0, 2, 1));

        Assert.Equal(0x80, target[0, 0]);
        Assert.Equal(0x40, target[1, 0]);
    }

    [Fact]
    public void Halved_each_pixel_is_the_plain_average_of_its_two_by_two_block()
    {
        var source = new TestPicture(64, 48);
        TestGpu.Noise(64, 48, seed: 3).CopyTo(source.Bytes, 0);
        var target = new TestPicture(32, 24);
        Scale(source, new DesktopRect(0, 0, 64, 48), target, new DesktopRect(0, 0, 32, 24));

        for (int y = 0; y < 24; y++)
        {
            for (int x = 0; x < 32; x++)
            {
                for (int channel = 0; channel < 3; channel++)
                {
                    int sum = Byte(source, 2 * x, 2 * y, channel) + Byte(source, (2 * x) + 1, 2 * y, channel)
                        + Byte(source, 2 * x, (2 * y) + 1, channel) + Byte(source, (2 * x) + 1, (2 * y) + 1, channel);
                    Assert.Equal((sum + 2) / 4, Byte(target, x, y, channel));
                }

                Assert.Equal(0xFF, Byte(target, x, y, 3));
            }
        }
    }

    [Fact]
    public void Scaled_by_a_fraction_each_pixel_weighs_the_source_pixels_by_how_much_of_each_it_covers()
    {
        // 3x3 into 2x2: each pixel drawn covers one and a half source pixels each way, so the top
        // left one covers all of (0, 0), half of (1, 0) and of (0, 1), and a quarter of (1, 1).
        var source = new TestPicture(3, 3);
        byte[,] levels = { { 0, 90, 30 }, { 180, 255, 60 }, { 120, 15, 240 } }; // [row, column]
        for (int y = 0; y < 3; y++)
        {
            for (int x = 0; x < 3; x++)
            {
                source[x, y] = levels[y, x];
            }
        }

        var target = new TestPicture(2, 2);
        Scale(source, new DesktopRect(0, 0, 3, 3), target, new DesktopRect(0, 0, 2, 2));

        Assert.Equal(88, target[0, 0]);  // (0 + 90/2 + 180/2 + 255/4) / 2.25 = 88.33
        Assert.Equal(75, target[1, 0]);  // (90/2 + 30 + 255/4 + 60/2) / 2.25 = 75
        Assert.Equal(125, target[0, 1]); // (180/2 + 255/4 + 120 + 15/2) / 2.25 = 125
        Assert.Equal(152, target[1, 1]); // (255/4 + 60/2 + 15/2 + 240) / 2.25 = 151.67
    }

    [Fact]
    public void Each_pixel_drawn_is_the_average_of_exactly_the_part_of_the_source_it_covers()
    {
        // Made smaller and larger, by whole and odd ratios, partly past the source's edges (black
        // there): every level is within rounding of the exact average over the pixel's footprint.
        var random = new Random(1207);
        double worst = 0;
        for (int round = 0; round < 400; round++)
        {
            var source = new TestPicture(random.Next(1, 40), random.Next(1, 40));
            random.NextBytes(source.Bytes);
            var from = new DesktopRect(random.Next(-4, source.Width), random.Next(-4, source.Height), random.Next(1, 48), random.Next(1, 48));
            var to = new DesktopRect(random.Next(0, 3), random.Next(0, 3), random.Next(1, 48), random.Next(1, 48));
            var target = new TestPicture(to.Right + 1, to.Bottom + 1);
            Scale(source, from, target, to);

            for (int y = to.Top; y < to.Bottom; y++)
            {
                for (int x = to.Left; x < to.Right; x++)
                {
                    for (int channel = 0; channel < 3; channel++)
                    {
                        double exact = ExactAverage(source, from, to, x - to.Left, y - to.Top, channel);
                        double error = Math.Abs(Byte(target, x, y, channel) - exact);
                        worst = Math.Max(worst, error);
                        Assert.True(error < 0.52, $"{from} drawn as {to}: ({x}, {y}) is {Byte(target, x, y, channel)}, not {exact:0.000}");
                    }
                }
            }
        }

        Assert.True(worst > 0.4, "the levels are not rounded to the nearest"); // and the test is not empty
    }

    [Fact]
    public void A_pixel_drawn_outside_a_redactions_box_takes_nothing_at_all_from_the_redacted_area()
    {
        // Pictures of many sizes made larger and smaller, by the same ratio both ways (as a window's
        // is) and not; the redacted area one colour, the rest of the part shown another, what lies
        // beside the part a third. Every pixel drawn outside the box ToPicture gives for the
        // redacted area is exactly the second colour: not a trace of the first, nor of the third.
        var random = new Random(20261207);
        int seen = 0;
        for (int round = 0; round < 3000; round++)
        {
            var source = new TestPicture(random.Next(1, 70), random.Next(1, 70));
            int left = random.Next(0, source.Width);
            int top = random.Next(0, source.Height);
            var shown = new DesktopRect(left, top, random.Next(1, source.Width - left + 1), random.Next(1, source.Height - top + 1));
            var secret = new DesktopRect(random.Next(shown.Left - 5, shown.Right + 2), random.Next(shown.Top - 5, shown.Bottom + 2), random.Next(1, 25), random.Next(1, 25));
            DesktopView view = round % 2 == 0
                ? DesktopView.FitWithin(shown, random.Next(1, 100), random.Next(1, 100))
                : new DesktopView(shown, new DesktopRect(random.Next(0, 3), random.Next(0, 3), random.Next(1, 100), random.Next(1, 100)));
            for (int y = 0; y < source.Height; y++)
            {
                for (int x = 0; x < source.Width; x++)
                {
                    byte[] colour = Inside(secret, x, y) && Inside(shown, x, y) ? SecretColour : Inside(shown, x, y) ? RestColour : BesideColour;
                    colour.CopyTo(source.Bytes, ((y * source.Width) + x) * 4);
                }
            }

            var picture = new TestPicture(view.Picture.Right, view.Picture.Bottom);
            Scale(source, shown, picture, view.Picture);

            DesktopRect? box = view.ToPicture(secret);
            bool shows = false;
            for (int y = view.Picture.Top; y < view.Picture.Bottom; y++)
            {
                for (int x = view.Picture.Left; x < view.Picture.Right; x++)
                {
                    bool rest = picture.Bytes.AsSpan(((y * picture.Width) + x) * 4, 4).SequenceEqual(RestColour);
                    Assert.True(rest || (box is { } inBox && Inside(inBox, x, y)), $"{shown} drawn as {view.Picture}: ({x}, {y}) outside {box} shows some of {secret}");
                    shows |= !rest;
                }
            }

            seen += shows ? 1 : 0;
        }

        Assert.True(seen > 1500, $"only {seen} of the pictures showed any of the redacted area"); // the test is not empty
    }

    [Fact]
    public void What_lies_past_the_edges_of_the_source_is_black()
    {
        var source = new TestPicture(100, 100, fill: 0xFF);
        var target = new TestPicture(200, 100, fill: 0x80);

        // The part asked for begins 100 pixels left of the source: at its own size, and halved.
        Scale(source, new DesktopRect(-100, 0, 200, 100), target, new DesktopRect(0, 0, 200, 100));
        Assert.Equal((0, 0xFF), (target[50, 50], target[150, 50]));

        var halved = new TestPicture(100, 50, fill: 0x80);
        Scale(source, new DesktopRect(-100, 0, 200, 100), halved, new DesktopRect(0, 0, 100, 50));
        Assert.Equal((0, 0xFF), (halved[20, 20], halved[80, 20]));
    }

    private static void Scale(TestPicture source, DesktopRect from, TestPicture target, DesktopRect to)
    {
        fixed (byte* sourcePixels = source.Bytes)
        fixed (byte* targetPixels = target.Bytes)
        {
            PictureScaler.Scale(sourcePixels, source.Width * 4, source.Width, source.Height, from, targetPixels, target.Width * 4, to);
        }
    }

    /// <summary>One byte of a pixel: 0 blue, 1 green, 2 red, 3 X.</summary>
    private static int Byte(TestPicture picture, int x, int y, int channel) => picture.Bytes[(((y * picture.Width) + x) * 4) + channel];

    private static bool Inside(DesktopRect rect, int x, int y) => x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;

    /// <summary>
    /// The exact average, in floating point, of the source under pixel (<paramref name="x"/>,
    /// <paramref name="y"/>) of <paramref name="to"/>: its footprint in <paramref name="from"/>,
    /// each source pixel weighted by how much of it lies inside, black past the source's edges.
    /// </summary>
    private static double ExactAverage(TestPicture source, DesktopRect from, DesktopRect to, int x, int y, int channel)
    {
        double left = from.Left + ((double)x * from.Width / to.Width);
        double right = from.Left + ((double)(x + 1) * from.Width / to.Width);
        double top = from.Top + ((double)y * from.Height / to.Height);
        double bottom = from.Top + ((double)(y + 1) * from.Height / to.Height);
        double sum = 0;
        for (int row = (int)Math.Floor(top); row < bottom; row++)
        {
            for (int column = (int)Math.Floor(left); column < right; column++)
            {
                if (column >= 0 && column < source.Width && row >= 0 && row < source.Height)
                {
                    double covered = (Math.Min(column + 1, right) - Math.Max(column, left)) * (Math.Min(row + 1, bottom) - Math.Max(row, top));
                    sum += covered * Byte(source, column, row, channel);
                }
            }
        }

        return sum / ((right - left) * (bottom - top));
    }
}
