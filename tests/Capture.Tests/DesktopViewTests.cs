using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// Where a part of the desktop is in a stream's picture (<see cref="DesktopView"/>), and the
/// scaling that puts it there (<see cref="PictureScaler"/>): a window scaled to fit its stream, and
/// what a redaction over it covers.
/// </summary>
public sealed unsafe class DesktopViewTests
{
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
}
