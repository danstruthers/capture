using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// A window as a stream of its own (<see cref="WindowCapturer"/>, <see cref="WindowFollower"/>):
/// which window it follows, its picture as the window moves and changes size, and what it shows
/// while there is none.
/// </summary>
public sealed unsafe class WindowCapturerTests : IDisposable
{
    // Two 640x360 screens side by side; in the desktop's picture each pixel's blue is its column / 5.
    private static readonly DisplayInfo[] Screens =
    [
        new(0, @"\\.\DISPLAY1", 0, 0, 640, 360, true),
        new(1, @"\\.\DISPLAY2", 640, 0, 640, 360, false),
    ];

    private static readonly WindowMatch Notepad = new("*Notepad*", null);

    private readonly FakeWindows _windows = new();
    private readonly FakeScreen _desktop = new(CaptureArea.ForDesktop(Screens));
    private readonly WindowCapturer _capturer;

    public WindowCapturerTests()
    {
        byte* pixels = (byte*)_desktop.Pixels;
        for (int y = 0; y < _desktop.Height; y++)
        {
            for (int x = 0; x < _desktop.Width; x++)
            {
                byte* pixel = pixels + ((y * _desktop.Width) + x) * 4;
                pixel[0] = (byte)(x / 5);
                pixel[1] = 0x11;
                pixel[2] = 0x22; // a colour: what the stream writes itself is grey
            }
        }

        _desktop.Still = true; // the pattern stays as it is
        _windows.Show(Window(1, "notes.txt - Notepad", new DesktopRect(100, 50, 320, 180)));
        _capturer = new WindowCapturer(CaptureArea.ForWindow(Notepad, new DesktopRect(100, 50, 320, 180), Screens), _desktop, _windows, new WindowFollower(_windows, Notepad, TimeSpan.Zero));
    }

    public void Dispose() => _capturer.Dispose();

    [Fact]
    public void The_stream_is_the_window_at_its_own_size_and_follows_it_as_it_moves()
    {
        Assert.Equal((320, 180, "window", SourceKind.Window), (_capturer.Width, _capturer.Height, _capturer.Id, _capturer.Kind));

        Capture();
        Assert.Equal(DesktopView.OneToOne(new DesktopRect(100, 50, 320, 180)), _capturer.View);
        Assert.Equal(new DesktopRect(100, 50, 320, 180), _desktop.Limit); // only the part under the window is read
        Assert.Equal(100 / 5, Pixel(0, 0));
        Assert.Equal(419 / 5, Pixel(319, 179));

        // Moved onto the second screen.
        _windows.Show(Window(1, "notes.txt - Notepad", new DesktopRect(800, 100, 320, 180)));
        Capture();
        Assert.True(_capturer.Changed);
        Assert.Equal(800 / 5, Pixel(0, 0));
        Assert.Equal(new DesktopRect(800, 100, 320, 180), _capturer.View!.Value.Shown);

        // Nothing moved, and the desktop did not change: the same picture.
        Capture();
        Assert.False(_capturer.Changed);
    }

    [Fact]
    public void A_larger_window_is_scaled_down_to_fit_the_stream_with_black_bars()
    {
        _windows.Show(Window(1, "notes.txt - Notepad", new DesktopRect(0, 0, 640, 180)));
        Capture();

        // Twice as wide, so half the size: 320x90 in the middle of 320x180.
        Assert.Equal(new DesktopRect(0, 45, 320, 90), _capturer.View!.Value.Picture);
        Assert.Equal(0, Pixel(160, 20));          // the bar above
        Assert.Equal(0, Pixel(160, 160));         // and below

        // Each pixel of the window is the plain average of the 2x2 block of the desktop it covers.
        byte* desktop = (byte*)_desktop.Pixels;
        byte* stream = (byte*)_capturer.Pixels;
        for (int y = 0; y < 90; y++)
        {
            for (int x = 0; x < 320; x++)
            {
                for (int channel = 0; channel < 3; channel++)
                {
                    int sum = 0;
                    for (int at = 0; at < 4; at++)
                    {
                        sum += desktop[((((2 * y) + (at / 2)) * _desktop.Width) + (2 * x) + (at % 2)) * 4 + channel];
                    }

                    Assert.Equal((sum + 2) / 4, stream[((((45 + y) * _capturer.Width) + x) * 4) + channel]);
                }
            }
        }
    }

    [Fact]
    public void A_smaller_window_is_shown_at_its_own_size_in_the_middle_pixel_for_pixel()
    {
        // A desktop of noise, so that a pixel out of place or blended shows.
        TestGpu.Noise(_desktop.Width, _desktop.Height, seed: 5).CopyTo(new Span<byte>((void*)_desktop.Pixels, _desktop.SizeInBytes));
        foreach (DesktopRect rect in new DesktopRect[] { new(203, 61, 201, 99), new(204, 63, 201, 99), new(600, 0, 320, 99), new(-50, 300, 101, 60) })
        {
            _windows.Show(Window(1, "notes.txt - Notepad", rect));
            Capture();

            // Never enlarged: 201x99 (and so on) in the middle of 320x180, black around it.
            var picture = new DesktopRect((320 - rect.Width) / 2, (180 - rect.Height) / 2, rect.Width, rect.Height);
            Assert.Equal(new DesktopView(rect, picture), _capturer.View);
            byte* desktop = (byte*)_desktop.Pixels;
            byte* stream = (byte*)_capturer.Pixels;
            for (int y = 0; y < _capturer.Height; y++)
            {
                for (int x = 0; x < _capturer.Width; x++)
                {
                    int desktopX = x - picture.Left + rect.Left;
                    int desktopY = y - picture.Top + rect.Top;
                    bool shown = x >= picture.Left && x < picture.Right && y >= picture.Top && y < picture.Bottom
                        && desktopX >= 0 && desktopX < _desktop.Width && desktopY >= 0 && desktopY < _desktop.Height;
                    ReadOnlySpan<byte> expected = shown ? new ReadOnlySpan<byte>(desktop + (((desktopY * _desktop.Width) + desktopX) * 4), 4) : [0, 0, 0, 0];
                    Assert.True(expected.SequenceEqual(new ReadOnlySpan<byte>(stream + (((y * _capturer.Width) + x) * 4), 4)), $"the window at {rect}: ({x}, {y}) is not {(shown ? "the desktop's pixel" : "black")}");
                }
            }
        }
    }

    [Fact]
    public void Without_a_window_the_stream_says_so_and_shows_nothing_of_the_desktop()
    {
        Capture();
        _windows.Show(Window(2, "Calculator", new DesktopRect(100, 50, 320, 180)));
        int desktopCaptures = _desktop.Captures;

        Capture();
        Assert.True(_capturer.Changed);
        Assert.Null(_capturer.View);
        Assert.Contains("\"*Notepad*\"", _capturer.Problem);
        Assert.Equal(desktopCaptures, _desktop.Captures); // the desktop is not even read
        var picture = TestPicture.Copy(_capturer.Pixels, _capturer.Width, _capturer.Height);
        Assert.Equal(0, picture[5, 5]);
        Assert.True(picture.WhitePixels(new DesktopRect(0, 0, 320, 180)) > 100, "WINDOW NOT FOUND is not written across it");
        Assert.True(Enumerable.Range(0, 320 * 180).All(i => picture.Bytes[i * 4] == picture.Bytes[(i * 4) + 2]), "something of the desktop shows");

        Capture();
        Assert.False(_capturer.Changed); // still none: the same picture

        _windows.Show(Window(3, "other.txt - Notepad", new DesktopRect(200, 0, 320, 180)));
        Capture();
        Assert.Null(_capturer.Problem);
        Assert.Equal(200 / 5, Pixel(0, 0));
    }

    [Fact]
    public void The_window_followed_is_kept_while_it_matches_and_another_is_taken_when_it_does_not()
    {
        var follower = new WindowFollower(_windows, Notepad, TimeSpan.Zero);
        WindowInfo first = Window(1, "notes.txt - Notepad", new DesktopRect(100, 50, 320, 180));
        WindowInfo second = Window(2, "todo.txt - Notepad", new DesktopRect(0, 0, 200, 100));

        _windows.Show(first);
        Assert.Equal(1, follower.Find()!.Handle);

        // Another matching window comes on top: the first one is still followed.
        _windows.Show(second, first);
        Assert.Equal(1, follower.Find()!.Handle);

        // The first one's title no longer matches: the other is taken.
        _windows.Show(second, first with { Title = "Save as" });
        Assert.Equal(2, follower.Find()!.Handle);

        _windows.Show();
        Assert.Null(follower.Find());
    }

    [Fact]
    public void A_window_out_of_sight_is_still_the_one_followed_and_another_is_taken_only_once_it_has_closed()
    {
        var follower = new WindowFollower(_windows, Notepad, TimeSpan.Zero);
        WindowInfo first = Window(1, "notes.txt - Notepad", new DesktopRect(100, 50, 320, 180));
        WindowInfo second = Window(2, "diary.txt - Notepad", new DesktopRect(0, 0, 200, 100));
        _windows.Show(first, second);
        Assert.Equal(1, follower.Find()!.Handle);

        // Minimized: the other Notepad, which may hold what is not to be shown, is not taken.
        _windows.Show(second);
        _windows.HideForNow(1);
        Assert.Null(follower.Find());
        Assert.Equal(1, follower.Hidden!.Handle);
        Assert.Null(follower.Find());

        // Restored: the same window again.
        _windows.Show(first, second);
        Assert.Equal(1, follower.Find()!.Handle);
        Assert.Null(follower.Hidden);

        // Closed: now the other is taken.
        _windows.Show(second);
        Assert.Equal(2, follower.Find()!.Handle);
        Assert.Null(follower.Hidden);
    }

    [Fact]
    public void While_the_window_is_out_of_sight_the_stream_says_so_and_shows_nothing_of_the_desktop()
    {
        Capture();
        Assert.Equal(100 / 5, Pixel(0, 0));

        _windows.Show(Window(2, "diary.txt - Notepad", new DesktopRect(200, 0, 320, 180)));
        _windows.HideForNow(1);
        int desktopCaptures = _desktop.Captures;
        Capture();
        Assert.True(_capturer.Changed);
        Assert.Null(_capturer.View);
        Assert.Contains("notes.txt - Notepad", _capturer.Problem);
        Assert.Contains("minimized", _capturer.Problem);
        Assert.Equal(desktopCaptures, _desktop.Captures); // neither the desktop nor the other Notepad is read
        var picture = TestPicture.Copy(_capturer.Pixels, _capturer.Width, _capturer.Height);
        Assert.True(picture.WhitePixels(new DesktopRect(0, 0, 320, 180)) > 100, "WINDOW NOT VISIBLE is not written across it");
        Assert.True(Enumerable.Range(0, 320 * 180).All(i => picture.Bytes[i * 4] == picture.Bytes[(i * 4) + 2]), "something of the desktop shows");

        Capture();
        Assert.False(_capturer.Changed); // still out of sight: the same picture

        // Closed while out of sight: no other window was asked for, so the other Notepad is taken now.
        _windows.Show(Window(2, "diary.txt - Notepad", new DesktopRect(200, 0, 320, 180)));
        Capture();
        Assert.True(_capturer.Changed);
        Assert.Null(_capturer.Problem);
        Assert.Equal(200 / 5, Pixel(0, 0));
    }

    [Fact]
    public void Without_a_window_it_is_looked_for_only_now_and_then()
    {
        long now = 0;
        var windows = new CountingWindows();
        var follower = new WindowFollower(windows, Notepad, TimeSpan.FromMilliseconds(500), () => now);

        Assert.Null(follower.Find());
        Assert.Null(follower.Find());
        Assert.Equal(1, windows.Listings);

        now = 600;
        Assert.Null(follower.Find());
        Assert.Equal(2, windows.Listings);
    }

    private static WindowInfo Window(nint handle, string title, DesktopRect rect) => FakeWindows.Window(handle, title, "notepad.exe", rect);

    private void Capture() => Assert.True(_capturer.Capture(out _));

    /// <summary>The grey level of a pixel of the window's stream.</summary>
    private int Pixel(int x, int y) => ((byte*)_capturer.Pixels)[((y * _capturer.Width) + x) * 4];

    /// <summary>Windows that are never there, counting how often they are listed.</summary>
    private sealed class CountingWindows : IWindowSource
    {
        public int Listings { get; private set; }

        public IReadOnlyList<WindowInfo> List()
        {
            Listings++;
            return [];
        }

        public WindowInfo? Find(nint handle) => null;

        public bool HiddenForNow(nint handle) => false;

        public IDisposable Watch(Action changed) => throw new NotSupportedException();
    }
}
