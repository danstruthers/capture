using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>What is captured: one area per screen or the whole desktop, which screens, and the size the video is encoded at.</summary>
public class CaptureAreaTests
{
    // This development machine's arrangement: a 2560x1440 primary screen, and a 1080p screen to its left.
    private static readonly DisplayInfo Primary = new(0, @"\\.\DISPLAY1", 0, 0, 2560, 1440, IsPrimary: true);
    private static readonly DisplayInfo Left = new(1, @"\\.\DISPLAY2", -1920, 0, 1920, 1080, IsPrimary: false);

    private static VideoSettings Settings(int? maxWidth = null, int? maxHeight = null) =>
        new(null, 2, H264Profile.Baseline, EncoderPreference.Software, maxWidth, maxHeight, JpegQuality: 60);

    [Fact]
    public void Separate_layout_makes_one_area_per_screen_named_by_screen_number()
    {
        IReadOnlyList<CaptureArea> areas = CaptureArea.ForLayout(ScreenLayout.Separate, [Primary, Left]);

        Assert.Equal(["screen1", "screen2"], areas.Select(a => a.Id));
        Assert.Equal([1, 2], areas.Select(a => a.Number));
        Assert.Equal(["Screen 1", "Screen 2"], areas.Select(a => a.Name));
        Assert.True(areas[0].IsPrimary);
        Assert.False(areas[1].IsPrimary);
        Assert.Equal((-1920, 0, 1920, 1080), (areas[1].Left, areas[1].Top, areas[1].Width, areas[1].Height));
    }

    [Fact]
    public void A_screen_carries_its_monitors_name_and_the_desktop_none()
    {
        DisplayInfo named = Primary with { Monitor = "DELL U2720Q" };

        CaptureArea screen = CaptureArea.ForScreen(named);
        Assert.Equal("DELL U2720Q", screen.Monitor);
        Assert.Equal("Screen 1, DELL U2720Q (2560x1440 at 0,0)", screen.ToString());
        Assert.Null(CaptureArea.ForScreen(Left).Monitor);
        Assert.Equal("Screen 2 (1920x1080 at -1920,0)", CaptureArea.ForScreen(Left).ToString());
        Assert.Null(CaptureArea.ForDesktop([named]).Monitor);
    }

    [FactNeeding(Needs.Screen)]
    public void Monitor_names_are_found_only_for_screens_there_are()
    {
        IReadOnlyList<DisplayInfo> screens = DisplayInfo.Enumerate();
        Assert.All(Capture.Interop.DisplayConfig.GetMonitorNames(), pair =>
        {
            Assert.Contains(screens, screen => screen.DeviceName.Equals(pair.Key, StringComparison.OrdinalIgnoreCase) && screen.Monitor == pair.Value);
            Assert.False(string.IsNullOrWhiteSpace(pair.Value));
        });
    }

    [Fact]
    public void Desktop_layout_makes_one_area_covering_every_screen()
    {
        CaptureArea desktop = Assert.Single(CaptureArea.ForLayout(ScreenLayout.Desktop, [Primary, Left]));

        Assert.Equal(CaptureArea.DesktopId, desktop.Id);
        Assert.Equal(0, desktop.Number);
        Assert.Equal((-1920, 0, 4480, 1440), (desktop.Left, desktop.Top, desktop.Width, desktop.Height));
        Assert.False(desktop.IsPrimary);
        Assert.Equal(2, desktop.Displays.Count);
    }

    [Fact]
    public void Video_keeps_the_screen_size_when_it_fits()
    {
        Assert.Equal((2560, 1440), OutputSize(CaptureArea.ForScreen(Primary), Settings()));
    }

    [Fact]
    public void Video_larger_than_encoders_accept_is_scaled_down_keeping_its_shape()
    {
        CaptureArea desktop = CaptureArea.ForDesktop([Primary, Left]);

        (int width, int height) = OutputSize(desktop, Settings());

        Assert.Equal(4096, width);
        Assert.Equal(1316, height); // 1440 * 4096 / 4480, made even
    }

    [Theory]
    [InlineData(1280, null, 1280, 720)]
    [InlineData(null, 540, 960, 540)]
    [InlineData(1280, 540, 960, 540)]   // the tighter limit wins
    [InlineData(5000, 3000, 2560, 1440)] // never scaled up
    public void Maximum_sizes_scale_the_video_down_keeping_its_shape(int? maxWidth, int? maxHeight, int width, int height)
    {
        Assert.Equal((width, height), OutputSize(CaptureArea.ForScreen(Primary), Settings(maxWidth, maxHeight)));
    }

    [Fact]
    public void Screens_are_chosen_by_number_and_none_named_means_all()
    {
        DisplayInfo[] both = [Primary, Left];

        Assert.Equal(both, DisplayInfo.Select(both, null));
        Assert.Equal(both, DisplayInfo.Select(both, []));
        Assert.Equal([Left], DisplayInfo.Select(both, [2]));
        Assert.Equal(both, DisplayInfo.Select(both, [2, 1])); // in the screens' own order
    }

    [Theory]
    [InlineData(3, 2, "Screen 3 does not exist: this computer has screens 1 to 2.")]
    [InlineData(0, 2, "Screen 0 does not exist: this computer has screens 1 to 2.")]
    [InlineData(2, 1, "Screen 2 does not exist: this computer has only screen 1.")]
    public void A_screen_that_is_not_there_is_reported(int number, int screens, string expected)
    {
        DisplayInfo[] displays = new[] { Primary, Left }[..screens];

        Assert.Equal(expected, Assert.Throws<ArgumentException>(() => DisplayInfo.Select(displays, [number])).Message);
    }

    [Fact]
    public void With_no_screen_at_all_nothing_can_be_captured()
    {
        Assert.Contains("No screen", Assert.Throws<InvalidOperationException>(() => DisplayInfo.Select([], null)).Message);
    }


    [Fact]
    public void A_region_is_cut_from_the_screens_it_overlaps()
    {
        // Across the two screens, in desktop pixels.
        CaptureArea across = CaptureArea.ForRegion(new RedactionPlace(new DesktopRect(-200, 100, 1000, 600), null), [Primary, Left]);
        Assert.Equal(("region", CaptureArea.RegionNumber, "Region", SourceKind.Region), (across.Id, across.Number, across.Name, across.Kind));
        Assert.Equal(new DesktopRect(-200, 100, 1000, 600), across.Rect);
        Assert.Equal([Primary, Left], across.Displays);
        Assert.False(across.IsPrimary);
        Assert.Null(across.Monitor);

        // On a screen: it moves with the screen. An odd size loses a pixel.
        CaptureArea onLeft = CaptureArea.ForRegion(RedactionPlace.Parse("2:10,20,641,361"), [Primary, Left]);
        Assert.Equal(new DesktopRect(-1910, 20, 640, 360), onLeft.Rect);
        Assert.Equal([Left], onLeft.Displays);

        // A whole screen.
        Assert.Equal(Primary.Rect, CaptureArea.ForRegion(RedactionPlace.Parse("1"), [Primary, Left]).Rect);
    }

    [Theory]
    [InlineData("3:0,0,640,360", "screen 3, which is not there")]
    [InlineData("0,0,40,360", "at least 64x64")]
    [InlineData("5000,0,640,360", "on none of the screens")]
    public void A_region_that_cannot_be_captured_is_refused(string region, string expected)
    {
        Assert.Contains(expected, Assert.Throws<ArgumentException>(() => CaptureArea.ForRegion(RedactionPlace.Parse(region), [Primary, Left])).Message);
    }

    [Fact]
    public void A_windows_stream_keeps_the_size_the_window_has_as_it_begins()
    {
        var notepad = new WindowMatch("*Notepad*", null);

        // An odd side is made a pixel longer, not shorter, so that the window fits and is shown pixel for pixel.
        CaptureArea seen = CaptureArea.ForWindow(notepad, new DesktopRect(-500, 40, 801, 600), [Primary, Left]);
        Assert.Equal(("window", CaptureArea.WindowNumber, SourceKind.Window), (seen.Id, seen.Number, seen.Kind));
        Assert.Equal(new DesktopRect(-500, 40, 802, 600), seen.Rect);
        Assert.True(DesktopView.FitWithin(new DesktopRect(-500, 40, 801, 600), seen.Width, seen.Height).IsOneToOne);
        Assert.Equal(new DesktopRect(0, 0, 800, 600), CaptureArea.ForWindow(notepad, new DesktopRect(0, 0, 800, 600), [Primary]).Rect); // even already
        Assert.Equal(new DesktopRect(0, 0, 64, 64), CaptureArea.ForWindow(notepad, new DesktopRect(0, 0, 9, 63), [Primary]).Rect);      // at least the smallest video
        Assert.Equal("Window \"*Notepad*\"", seen.Name);
        Assert.Same(notepad, seen.Window);
        Assert.Equal([Primary, Left], seen.Displays); // it can go to any of them

        CaptureArea unseen = CaptureArea.ForWindow(new WindowMatch(null, "notepad"), null, [Primary]);
        Assert.Equal((1280, 720), (unseen.Width, unseen.Height));
        Assert.Equal("Window process=notepad", unseen.Name);
        Assert.False(unseen.IsPrimary);
    }
    private static (int Width, int Height) OutputSize(CaptureArea area, VideoSettings settings) =>
        VideoPipeline.ChooseOutputSize(area.Width, area.Height, area.Name, settings);
}
