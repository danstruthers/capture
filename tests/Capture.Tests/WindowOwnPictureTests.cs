using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// A window's stream that shows the window's own picture (--window-source window,
/// <see cref="WindowCapturer"/> over an <see cref="IWindowContent"/>): where the picture goes,
/// when it counts as changed, what the stream says while there is none, and that it never shows
/// the screen in its place. A stand-in gives the pictures; Windows.Graphics.Capture itself is in
/// <see cref="GraphicsCaptureWindowTests"/>.
/// </summary>
[Collection(MediaFoundationCollection.Name)] // takes the log's output (LogLines)
public sealed unsafe class WindowOwnPictureTests : IDisposable
{
    // Two 640x360 screens side by side.
    private static readonly DisplayInfo[] Screens =
    [
        new(0, @"\\.\DISPLAY1", 0, 0, 640, 360, true),
        new(1, @"\\.\DISPLAY2", 640, 0, 640, 360, false),
    ];

    private static readonly WindowMatch Notepad = new("*Notepad*", null);

    private readonly FakeWindows _windows = new();
    private readonly FakeWindowContent _content = new();
    private readonly WindowCapturer _capturer;
    private long _now;

    public WindowOwnPictureTests()
    {
        _windows.Show(Window(1, "notes.txt - Notepad", new DesktopRect(100, 50, 320, 180)));
        CaptureArea area = CaptureArea.ForWindow(Notepad, new DesktopRect(100, 50, 320, 180), Screens, WindowSource.Window);
        _capturer = new WindowCapturer(area, _content, _windows, new WindowFollower(_windows, Notepad, TimeSpan.Zero), () => _now);
    }

    public void Dispose() => _capturer.Dispose();

    [Fact]
    public void The_stream_is_the_windows_own_picture_where_the_window_is_and_a_new_picture_that_is_the_same_changes_nothing()
    {
        TestPicture picture = Noise(320, 180, seed: 1);
        _content.Send(1, picture);

        Capture();
        Assert.True(_capturer.Changed);
        Assert.Equal(new DesktopView(new DesktopRect(100, 50, 320, 180), new DesktopRect(0, 0, 320, 180), Window: 1), _capturer.View);
        Assert.Equal(picture.Bytes, Shown().Bytes);
        Assert.Equal(_content.Method, _capturer.Method);
        Assert.Null(_capturer.Problem);

        // No new picture, though the window moved: the same picture, the window's new place. That
        // changes the picture all the same: the boxes over it are in other places.
        _windows.Show(Window(1, "notes.txt - Notepad", new DesktopRect(700, 100, 320, 180)));
        Capture();
        Assert.True(_capturer.Changed);
        Assert.Equal(new DesktopRect(700, 100, 320, 180), _capturer.View!.Value.Shown);
        Assert.Equal(1, _content.Draws);

        // Where it was, with no new picture: unchanged.
        Capture();
        Assert.False(_capturer.Changed);
        Assert.Equal(1, _content.Draws);

        // The same picture again, as Windows 10 sends it whenever it composes the screen: read, but unchanged.
        _content.SendAgain(1);
        Capture();
        Assert.Equal(2, _content.Draws);
        Assert.False(_capturer.Changed);
        Assert.Equal(picture.Bytes, Shown().Bytes);

        // Another picture: changed.
        TestPicture next = Noise(320, 180, seed: 2);
        _content.Send(1, next);
        Capture();
        Assert.True(_capturer.Changed);
        Assert.Equal(next.Bytes, Shown().Bytes);
    }

    [Fact]
    public void A_smaller_picture_is_shown_at_its_own_size_in_the_middle_and_a_larger_one_scaled_down()
    {
        // The window's picture is what places it: its size, at the window's top-left corner.
        TestPicture small = Noise(201, 99, seed: 3);
        _content.Send(1, small);
        Capture();
        var middle = new DesktopRect(59, 40, 201, 99);
        Assert.Equal(new DesktopView(new DesktopRect(100, 50, 201, 99), middle, Window: 1), _capturer.View);
        TestPicture shown = Shown();
        for (int y = 0; y < 180; y++)
        {
            for (int x = 0; x < 320; x++)
            {
                bool inside = x >= middle.Left && x < middle.Right && y >= middle.Top && y < middle.Bottom;
                ReadOnlySpan<byte> expected = inside ? small.Bytes.AsSpan((((y - middle.Top) * 201) + x - middle.Left) * 4, 4) : [0, 0, 0, 0];
                Assert.True(expected.SequenceEqual(shown.Bytes.AsSpan(((y * 320) + x) * 4, 4)), $"({x}, {y}) is not {(inside ? "the window's pixel" : "black")}");
            }
        }

        // Twice the stream's size: half the size, each pixel the plain average of a 2x2 block, filling it.
        TestPicture large = Noise(640, 360, seed: 4);
        _content.Send(1, large);
        Capture();
        Assert.True(_capturer.Changed);
        Assert.Equal(new DesktopView(new DesktopRect(100, 50, 640, 360), new DesktopRect(0, 0, 320, 180), Window: 1), _capturer.View);
        shown = Shown();
        for (int channel = 0; channel < 3; channel++)
        {
            int sum = large.Bytes[(((20 * 640) + 30) * 4) + channel] + large.Bytes[(((20 * 640) + 31) * 4) + channel]
                + large.Bytes[(((21 * 640) + 30) * 4) + channel] + large.Bytes[(((21 * 640) + 31) * 4) + channel];
            Assert.Equal((sum + 2) / 4, shown.Bytes[(((10 * 320) + 15) * 4) + channel]);
        }

        // Back to the small one: what the large one covered is black again.
        _content.Send(1, small);
        Capture();
        Assert.Equal(0, Shown()[5, 5]);
    }

    [Fact]
    public void A_window_that_cannot_be_captured_says_why_and_never_the_screen()
    {
        using var log = new LogLines();
        _content.Refusals[1] = "Windows will not capture it (Access is denied (0x80070005))";

        Assert.True(_capturer.Capture(out string? problem));
        Assert.Null(problem); // the card is a picture to send
        Assert.True(_capturer.Changed);
        Assert.Null(_capturer.View);
        Assert.Contains("notes.txt - Notepad", _capturer.Problem);
        Assert.Contains("cannot be captured", _capturer.Problem);
        Assert.Contains("Access is denied", _capturer.Problem);
        TestPicture card = Shown();
        Assert.True(card.WhitePixels(new DesktopRect(0, 0, 320, 180)) > 100, "WINDOW CANNOT BE CAPTURED is not written across it");
        Assert.True(Enumerable.Range(0, 320 * 180).All(i => card.Bytes[i * 4] == card.Bytes[(i * 4) + 2]), "something other than the card shows");

        Capture();
        Assert.False(_capturer.Changed); // the same card
        Assert.Single(log.Matching("cannot be captured on its own")); // said once

        // Once it can be captured, it is shown.
        _content.Refusals.Clear();
        _content.Send(1, Noise(320, 180, seed: 5));
        Capture();
        Assert.True(_capturer.Changed);
        Assert.Null(_capturer.Problem);
        Assert.NotNull(_capturer.View);
        Assert.Single(log.Matching("is being captured again"));
    }

    [Fact]
    public void Until_the_first_picture_comes_the_stream_is_black_and_if_none_comes_it_says_so()
    {
        Capture();
        Assert.True(_capturer.Changed);
        Assert.Null(_capturer.View);
        Assert.Null(_capturer.Problem);
        Assert.Equal(0, Shown().WhitePixels(new DesktopRect(0, 0, 320, 180))); // plain black, no card yet

        _now += (long)WindowCapturer.FirstPictureTimeout.TotalMilliseconds;
        Capture();
        Assert.True(_capturer.Changed);
        Assert.Contains("no picture", _capturer.Problem);
        Assert.True(Shown().WhitePixels(new DesktopRect(0, 0, 320, 180)) > 100, "the stream does not say why");

        _content.Send(1, Noise(320, 180, seed: 6));
        Capture();
        Assert.Null(_capturer.Problem);
        Assert.NotNull(_capturer.View);
    }

    [Fact]
    public void The_capture_is_kept_while_the_window_is_out_of_sight_and_let_go_when_it_closes_or_nobody_watches()
    {
        _content.Send(1, Noise(320, 180, seed: 7));
        Capture();
        Assert.Equal((1, 0), (_content.Starts, _content.Stops));

        // Minimized: the stream says so, and the capture waits for it.
        _windows.Show();
        _windows.HideForNow(1);
        Capture();
        Assert.Contains("minimized", _capturer.Problem);
        Assert.Equal((1, 0, (nint)1), (_content.Starts, _content.Stops, _content.Following));

        // Restored: the same capture.
        _windows.Show(Window(1, "notes.txt - Notepad", new DesktopRect(100, 50, 320, 180)));
        Capture();
        Assert.Null(_capturer.Problem);
        Assert.Equal((1, 0), (_content.Starts, _content.Stops));

        // Nobody wants pictures: Windows stops capturing (and its border goes); they come again when wanted.
        _capturer.SetActive(false);
        Assert.Equal(1, _content.Stops);
        _capturer.SetActive(true);
        Capture();
        Assert.Equal(2, _content.Starts);

        // Closed: let go.
        _windows.Show();
        Capture();
        Assert.Contains("can be seen", _capturer.Problem);
        Assert.Equal((nint)0, _content.Following);
    }

    [Fact]
    public void Another_window_taken_in_its_place_never_shows_the_first_ones_picture()
    {
        _content.Send(1, Noise(320, 180, seed: 8));
        Capture();

        // The first Notepad closes; the next has sent nothing yet: black, not the first one's picture.
        _windows.Show(Window(2, "diary.txt - Notepad", new DesktopRect(0, 0, 320, 180)));
        Capture();
        Assert.Equal((nint)2, _content.Following);
        Assert.Null(_capturer.View);
        Assert.Equal(0, Shown().WhitePixels(new DesktopRect(0, 0, 320, 180)));
        Assert.True(Shown().Bytes.All(value => value == 0), "the first window's picture still shows");

        TestPicture second = Noise(320, 180, seed: 9);
        _content.Send(2, second);
        Capture();
        Assert.Equal(second.Bytes, Shown().Bytes);
        Assert.Equal((nint)2, _capturer.View!.Value.Window);
    }

    [Fact]
    public void A_picture_that_cannot_be_read_leaves_the_last_one()
    {
        TestPicture picture = Noise(320, 180, seed: 10);
        _content.Send(1, picture);
        Capture();

        _content.FailDraw = true;
        _content.Send(1, Noise(320, 180, seed: 11));
        Assert.False(_capturer.Capture(out string? problem));
        Assert.Contains("could not be read", problem);
        Assert.False(_capturer.Changed);
        Assert.Equal(picture.Bytes, Shown().Bytes);
    }

    [Fact]
    public void Redactions_paused_screens_and_rules_for_other_windows_cover_their_part_of_the_window_and_its_own_rule_all_of_it()
    {
        // The window across both screens: 140 pixels on screen 1, 180 on screen 2.
        var privacy = new Privacy(new MediaClock());
        using var stream = new StreamPrivacy(_capturer, null, privacy);
        _windows.Show(Window(1, "notes.txt - Notepad", new DesktopRect(500, 50, 320, 180)));
        _content.Send(1, new TestPicture(320, 180, fill: 0xFF));
        privacy.Add(new DesktopRect(520, 60, 40, 40), RedactionKind.Display);
        privacy.PauseScreen(2, PauseReason.Break);

        TestPicture shown = Painted(stream);
        Assert.Equal(0, shown[30, 20]);     // the redaction, where the window lies over it
        Assert.Equal(0, shown[150, 6]);     // the paused screen's part of the window
        Assert.Equal(0xFF, shown[100, 150]); // the rest of the window

        // A privacy rule that covers this window: all of it, though its box is only where the window was on the screens.
        PrivacyRule rule = PrivacyRule.Parse("redact; window=*Notepad*");
        privacy.SetRuled([new RuleRedaction(rule, 1, "notes.txt - Notepad", new DesktopRect(400, 50, 240, 180))]);
        shown = Painted(stream);
        Assert.Contains(new DesktopRect(0, 0, 320, 180), stream.Mask!.Boxes.Select(box => box.Rect));
        Assert.Equal([0, 0, 0, 0], new[] { shown[5, 5], shown[314, 174], shown[100, 150], shown[300, 10] });

        // A rule that covers another window over this one: covered where that window is, as on the
        // screens, for Windows 10 puts a dialog the window owns in its picture while the dialog lies within it.
        privacy.SetRuled([new RuleRedaction(rule, 5, "Password - Notepad", new DesktopRect(520, 120, 100, 50))]);
        shown = Painted(stream);
        Assert.Contains(new DesktopRect(20, 70, 100, 50), stream.Mask!.Boxes.Select(box => box.Rect));
        Assert.Equal(0, shown[30, 80]);
        Assert.Equal(0xFF, shown[100, 150]);
    }

    [Fact]
    public void Its_own_rule_covers_all_of_the_window_when_it_is_off_the_screens_too()
    {
        var privacy = new Privacy(new MediaClock());
        using var stream = new StreamPrivacy(_capturer, null, privacy);
        PrivacyRule rule = PrivacyRule.Parse("redact; window=*Notepad*");
        DesktopRect screens = DesktopRect.Bounds(Screens.Select(screen => screen.Rect));

        // Moved below the screens but for a strip 2 pixels high, then off them altogether: its own
        // picture is still captured, and its rule's redaction still covers all of it.
        foreach (DesktopRect place in new[] { new DesktopRect(100, 358, 320, 180), new DesktopRect(100, 2000, 320, 180) })
        {
            _windows.Show(Window(1, "notes.txt - Notepad", place));
            _content.Send(1, new TestPicture(320, 180, fill: 0xFF));
            privacy.SetRuled([.. PrivacyControl.Placed([new RuleRedaction(rule, 1, "notes.txt - Notepad", place)], screens)]);
            TestPicture shown = Painted(stream);
            Assert.Contains(new DesktopRect(0, 0, 320, 180), stream.Mask!.Boxes.Select(box => box.Rect));
            Assert.Equal([0, 0, 0, 0], new[] { shown[5, 5], shown[314, 174], shown[100, 150], shown[300, 10] });
        }

        // On the screens again: cut to them, as before.
        DesktopRect across = new(500, 300, 320, 180);
        Assert.Equal(new DesktopRect(500, 300, 320, 60), Assert.Single(PrivacyControl.Placed([new RuleRedaction(rule, 1, "notes.txt - Notepad", across)], screens)).Area);

        // A window too small to redact gets none.
        Assert.Empty(PrivacyControl.Placed([new RuleRedaction(rule, 2, "tiny - Notepad", new DesktopRect(100, 2000, 3, 3))], screens));
    }

    /// <summary>A picture of noise, every pixel opaque, as Windows sends a window's picture.</summary>
    internal static TestPicture Noise(int width, int height, int seed)
    {
        var picture = new TestPicture(width, height);
        TestGpu.Noise(width, height, seed).CopyTo(picture.Bytes, 0);
        return picture;
    }

    private static WindowInfo Window(nint handle, string title, DesktopRect rect) => FakeWindows.Window(handle, title, "notepad.exe", rect);

    private void Capture() => Assert.True(_capturer.Capture(out _));

    private TestPicture Shown() => TestPicture.Copy(_capturer.Pixels, _capturer.Width, _capturer.Height);

    /// <summary>Captures the window, and paints over a copy of its picture what the stream would: its boxes, where this picture shows them.</summary>
    private TestPicture Painted(StreamPrivacy stream)
    {
        Assert.Null(stream.Decide(0, out _));
        Capture();
        Assert.Equal(PrivacyPaint.BlankBoxes, stream.PaintFor());
        TestPicture picture = Shown();
        picture.Paint(stream.Mask!);
        return picture;
    }
}
