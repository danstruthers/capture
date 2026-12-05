using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// The camera in a corner of the streams of the screens (--camera-inset): where it goes, how it is
/// scaled once for each stream, and when it is there at all.
/// </summary>
public sealed unsafe class CameraInsetTests
{
    [Theory]
    [InlineData("bottom-right", nameof(InsetCorner.BottomRight), InsetPlacement.DefaultPercent)]
    [InlineData("Top-Left/10", nameof(InsetCorner.TopLeft), 10)]
    [InlineData("top-right/50%", nameof(InsetCorner.TopRight), 50)]
    [InlineData(" bottom-left / 33 ", nameof(InsetCorner.BottomLeft), 33)]
    public void A_placement_is_a_corner_and_a_share_of_the_width(string text, string corner, int percent)
    {
        Assert.Equal(new InsetPlacement(Enum.Parse<InsetCorner>(corner), percent), InsetPlacement.Parse(text));
    }

    [Theory]
    [InlineData("middle")]
    [InlineData("bottom-right/9")]
    [InlineData("bottom-right/51")]
    [InlineData("bottom-right/big")]
    public void A_placement_that_is_not_one_is_refused(string text)
    {
        Assert.Throws<FormatException>(() => InsetPlacement.Parse(text));
    }

    [Fact]
    public void The_inset_keeps_the_cameras_shape_in_its_corner_a_little_way_from_the_edges()
    {
        // A quarter of a 1920x1080 stream's width, for a 16:9 camera: 480x270, 18 pixels from the edges.
        Assert.Equal(new DesktopRect(1920 - 18 - 480, 1080 - 18 - 270, 480, 270), new InsetPlacement(InsetCorner.BottomRight, 25).Place(1920, 1080, 1280, 720));
        Assert.Equal(new DesktopRect(18, 18, 480, 270), new InsetPlacement(InsetCorner.TopLeft, 25).Place(1920, 1080, 1280, 720));

        // A wide, low stream: the inset is made smaller to fit its height.
        DesktopRect low = new InsetPlacement(InsetCorner.TopRight, 50).Place(1000, 200, 640, 480);
        Assert.True(low.Bottom <= 200 && low.Height == 200 - (2 * low.Top), $"{low} does not fit");
        Assert.Equal(low.Height * 640 / 480, low.Width);
    }

    [Fact]
    public void Each_stream_scales_a_new_camera_picture_once_and_paints_it_over_its_pictures()
    {
        var inset = new CameraInset(new InsetPlacement(InsetCorner.BottomRight, 25));
        var painter = inset.PainterFor(640, 360);
        Assert.False(painter.Refresh()); // no camera picture yet: nothing changes
        Assert.False(painter.Showing);

        var camera = new TestPicture(320, 180, fill: 0xFF);
        Show(inset, camera);
        Assert.True(painter.Refresh());
        Assert.False(painter.Refresh()); // the same picture: nothing to do

        var screen = new TestPicture(640, 360, fill: 0x40);
        fixed (byte* pixels = screen.Bytes)
        {
            painter.Paint(pixels);
        }

        DesktopRect rect = painter.Rect;
        Assert.Equal(new DesktopRect(640 - 6 - 160, 360 - 6 - 90, 160, 90), rect);
        Assert.Equal(0xFF, screen[rect.Left + 80, rect.Top + 45]); // the camera
        Assert.Equal(0x30, screen[rect.Left, rect.Top]);            // its frame
        Assert.Equal(0x40, screen[rect.Left - 1, rect.Top + 45]);  // the screen beside it

        inset.Hide();
        Assert.True(painter.Refresh());
        Assert.False(painter.Showing);
    }

    private static void Show(CameraInset inset, TestPicture picture)
    {
        fixed (byte* pixels = picture.Bytes)
        {
            inset.Show((IntPtr)pixels, picture.Width, picture.Height);
        }
    }
}
