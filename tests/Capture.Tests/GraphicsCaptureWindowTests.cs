using System.Diagnostics;
using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// Windows.Graphics.Capture on this machine's own desktop (<see cref="GraphicsCaptureWindow"/>,
/// --window-source window): a window of the test's own, covered by another of its own, is
/// captured as itself, and so is a window's stream that follows it by its title. Only the test's
/// own windows are made, captured and closed. Skipped without an interactive desktop.
/// </summary>
public sealed unsafe class GraphicsCaptureWindowTests
{
    private const int TargetFill = 0x2080C0;
    private const int TargetCorner = 0xE04010;
    private const int CoverFill = 0x10E010;

    [FactNeeding(Needs.Screen)]
    public void A_covered_window_is_captured_as_itself_and_not_as_what_covers_it()
    {
        using Covered covered = Covered.Make();
        using var capture = new GraphicsCaptureWindow(cursor: false);

        Assert.Null(capture.Follow(covered.Target.Handle));
        Assert.True(WaitForPicture(capture), "no picture of the window came");
        Assert.Equal((covered.Target.Rect.Width, covered.Target.Rect.Height), capture.Size);
        Assert.Equal(GraphicsCaptureWindow.MethodName, capture.Method);

        var picture = new TestPicture(covered.Target.Rect.Width, covered.Target.Rect.Height);
        fixed (byte* pixels = picture.Bytes)
        {
            Assert.True(capture.Draw(pixels, picture.Width * 4, new DesktopRect(0, 0, picture.Width, picture.Height)));
        }

        // Every pixel is the window's own: on this PC's HDR screen too, Windows gives SDR content its own colours.
        Assert.Null(FirstWrong(picture, covered.Target, new DesktopRect(0, 0, picture.Width, picture.Height)));
    }

    [FactNeeding(Needs.Screen)]
    public void A_window_Windows_does_not_capture_on_its_own_is_refused_saying_why()
    {
        DisplayInfo primary = Machine.Displays.First(display => display.IsPrimary);
        using var tool = new TestWindow($"Capture.Tests tool window {Guid.NewGuid():N}", new DesktopRect(primary.Left + 140, primary.Top + 140, 200, 120), CoverFill, CoverFill);
        using var capture = new GraphicsCaptureWindow(cursor: false);

        string? refusal = capture.Follow(tool.Handle);
        Assert.NotNull(refusal);
        Assert.Contains("this kind of window", refusal);
        Assert.Null(capture.Size);
        Assert.Equal(refusal, capture.Follow(tool.Handle)); // not tried again at once
    }

    [FactNeeding(Needs.Screen)]
    public void A_windows_stream_follows_a_covered_window_by_its_title_and_shows_it_as_itself()
    {
        using Covered covered = Covered.Make();
        var match = new WindowMatch(covered.Target.Title, null);
        CaptureArea area = CaptureArea.ForWindow(match, covered.Target.Rect, Machine.Displays, WindowSource.Window);
        using var capturer = new WindowCapturer(area, new GraphicsCaptureWindow(cursor: false), DesktopWindows.Instance);

        // The first picture can take a moment to come (seconds, on a busy PC, while the capturer says it cannot be captured and tries again); until then the stream is black.
        long until = Stopwatch.GetTimestamp() + (15 * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < until && capturer.View is null)
        {
            Assert.True(capturer.Capture(out _));
            Thread.Sleep(capturer.View is null ? 20 : 0);
        }

        Assert.True(capturer.View is not null, $"the window's picture never came ({capturer.Problem})");
        DesktopView view = capturer.View.Value;
        Assert.Equal(covered.Target.Handle, view.Window);
        Assert.Equal(covered.Target.Rect, view.Shown);
        Assert.Equal(GraphicsCaptureWindow.MethodName, capturer.Method);
        Assert.Null(capturer.Problem);

        TestPicture picture = TestPicture.Copy(capturer.Pixels, capturer.Width, capturer.Height);
        Assert.Null(FirstWrong(picture, covered.Target, view.Picture));
    }

    /// <summary>Waits up to 15 s for the first picture (it can take seconds on a busy PC); whether it came.</summary>
    private static bool WaitForPicture(GraphicsCaptureWindow capture)
    {
        long until = Stopwatch.GetTimestamp() + (15 * Stopwatch.Frequency);
        while (!capture.Update())
        {
            if (Stopwatch.GetTimestamp() > until)
            {
                return false;
            }

            Thread.Sleep(20);
        }

        return true;
    }

    /// <summary>The first pixel of <paramref name="at"/> in the picture that is not the window's own colour there (within 2 levels), saying what it is instead; null if none.</summary>
    private static string? FirstWrong(TestPicture picture, TestWindow window, DesktopRect at)
    {
        for (int y = 0; y < at.Height; y++)
        {
            for (int x = 0; x < at.Width; x++)
            {
                int expected = window.ColorAt(x, y);
                int i = (((at.Top + y) * picture.Width) + at.Left + x) * 4;
                int actual = (picture.Bytes[i + 2] << 16) | (picture.Bytes[i + 1] << 8) | picture.Bytes[i];
                if (Math.Abs((expected >> 16) - (actual >> 16)) > 2 || Math.Abs(((expected >> 8) & 0xFF) - ((actual >> 8) & 0xFF)) > 2 || Math.Abs((expected & 0xFF) - (actual & 0xFF)) > 2)
                {
                    return $"({x}, {y}) of the window is {actual:X6}, not {expected:X6}{(actual == CoverFill ? " (the window over it)" : string.Empty)}";
                }
            }
        }

        return null;
    }

    /// <summary>A window of the test's own, 300x200 on the primary screen, with another of its own right in front of it, covering all of it.</summary>
    private sealed class Covered : IDisposable
    {
        private Covered(TestWindow target, TestWindow cover)
        {
            Target = target;
            Cover = cover;
        }

        public TestWindow Target { get; }

        public TestWindow Cover { get; }

        public static Covered Make()
        {
            DisplayInfo primary = Machine.Displays.First(display => display.IsPrimary);
            var rect = new DesktopRect(primary.Left + 120, primary.Top + 120, 300, 200);
            var target = new TestWindow($"Capture.Tests covered window {Guid.NewGuid():N}", rect, TargetFill, TargetCorner, capturable: true);
            var cover = new TestWindow("Capture.Tests covering window", rect, CoverFill, CoverFill);
            target.PutBehind(cover);
            Assert.True(target.IsBehind(cover), "the covering window is not in front of the other");
            return new Covered(target, cover);
        }

        public void Dispose()
        {
            Cover.Dispose();
            Target.Dispose();
        }
    }
}
