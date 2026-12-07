using Capture.Interop;
using Capture.Video;
using TerraFX.Interop.Windows;

namespace Capture.Tests;

/// <summary>What one stream may show (<see cref="StreamPrivacy"/>): which pause wins, and the copies the encoders get.</summary>
[Collection(MediaFoundationCollection.Name)]
public sealed unsafe class StreamPrivacyTests
{
    private static readonly DisplayInfo Screen1 = new(0, @"\.\DISPLAY1", 0, 0, TestFrames.Width, TestFrames.Height, true);

    private readonly MediaClock _clock = new();

    [Fact]
    public void The_recordings_pause_wins_over_the_cameras_own()
    {
        var pauses = new PauseTimeline(_clock);
        var privacy = new Privacy(_clock);
        using var camera = new FakeFrameSource("camera", kind: SourceKind.Camera);
        using var stream = new StreamPrivacy(camera, pauses, privacy);

        Assert.Null(stream.Decide(_clock.Now, out _));

        privacy.PauseCamera(PauseReason.Break);
        Assert.Equal(PauseReason.Break, stream.Decide(_clock.Now, out bool changed));
        Assert.True(changed && stream.ShowingCard);

        pauses.Begin(PauseReason.Pci);
        Assert.Equal(PauseReason.Pci, stream.Decide(_clock.Now, out changed));
        Assert.True(changed); // another reason: another card

        pauses.End();
        privacy.PauseCamera(null);
        Assert.Null(stream.Decide(_clock.Now, out changed));
        Assert.True(changed && !stream.ShowingCard); // the picture has to be sent again
    }

    [Fact]
    public void A_screen_stream_pauses_with_its_screen_and_a_camera_ignores_screens()
    {
        var privacy = new Privacy(_clock);
        using var screen = new FakeScreen(CaptureArea.ForScreen(Screen1));
        using var camera = new FakeFrameSource("camera", kind: SourceKind.Camera);
        using var screenStream = new StreamPrivacy(screen, null, privacy);
        using var cameraStream = new StreamPrivacy(camera, null, privacy);

        privacy.PauseScreen(1, PauseReason.Privacy);

        Assert.Equal(PauseReason.Privacy, screenStream.Decide(_clock.Now, out _));
        Assert.Null(cameraStream.Decide(_clock.Now, out _));
    }

    [Fact]
    public void Pausing_the_camera_pauses_every_camera_and_no_screen()
    {
        var privacy = new Privacy(_clock);
        using var screen = new FakeScreen(CaptureArea.ForScreen(Screen1));
        using var first = new FakeCamera(new CameraDevice("id-webcam", "Webcam", 1), (1280, 720));
        using var second = new FakeCamera(new CameraDevice("id-document", "Document camera", 2), (1280, 720), new CameraSlot(1));
        using var screenStream = new StreamPrivacy(screen, null, privacy);
        using var firstStream = new StreamPrivacy(first, null, privacy);
        using var secondStream = new StreamPrivacy(second, null, privacy);

        privacy.PauseCamera(PauseReason.Pci);

        Assert.Equal(PauseReason.Pci, firstStream.Decide(_clock.Now, out _));
        Assert.Equal(PauseReason.Pci, secondStream.Decide(_clock.Now, out _));
        Assert.True(firstStream.ShowingCard && secondStream.ShowingCard);
        Assert.Null(screenStream.Decide(_clock.Now, out _));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Every_copy_of_a_picture_has_the_blur_over_it_and_nothing_else_changes()
    {
        var privacy = new Privacy(_clock);
        using var screen = new FakeScreen(CaptureArea.ForScreen(Screen1));
        using var stream = new StreamPrivacy(screen, null, privacy);
        byte* pixels = (byte*)screen.Pixels;
        for (int i = 0; i < screen.SizeInBytes; i++)
        {
            pixels[i] = (byte)(i / 4 % 7 * 30); // thin stripes, which a blur cannot keep
        }

        privacy.Add(new DesktopRect(0, 0, 320, 180), RedactionKind.Display, new RedactionLook(RedactionVideo.Blur));
        stream.Decide(_clock.Now, out _);
        byte[] first = Copy(stream, timestamp: 1);
        byte[] second = Copy(stream, timestamp: 1); // the other encoder's copy of the same picture

        Assert.Equal(first, second);
        int inside = (10 * TestFrames.Width + 10) * 4;
        int outside = (300 * TestFrames.Width + 600) * 4;
        Assert.NotEqual(pixels[inside], first[inside]);
        Assert.Equal(pixels[outside], first[outside]);
    }


    [FactNeeding(Needs.MediaFoundation)]
    public void On_a_windows_stream_each_copy_has_the_boxes_where_that_picture_shows_them()
    {
        var privacy = new Privacy(_clock);
        CaptureArea window = CaptureArea.ForWindow(new WindowMatch("*", null), new DesktopRect(0, 0, TestFrames.Width, TestFrames.Height), [Screen1]);
        using var screen = new FakeScreen(window);
        using var stream = new StreamPrivacy(screen, null, privacy);
        privacy.Add(new DesktopRect(100, 100, 50, 50), RedactionKind.Display);
        stream.Decide(_clock.Now, out _);
        int at = ((105 * TestFrames.Width) + 105) * 4; // inside the box, away from its text
        Assert.Equal(0, Copy(stream, timestamp: 1)[at]);

        // The window moved 100 pixels right between pictures: the box moved left in the picture.
        screen.View = DesktopView.OneToOne(new DesktopRect(100, 0, TestFrames.Width, TestFrames.Height));
        byte[] moved = Copy(stream, timestamp: 2);
        Assert.Equal(0x80, moved[at]);
        Assert.Equal(0, moved[((105 * TestFrames.Width) + 5) * 4]);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void The_cameras_inset_is_painted_over_the_boxes_but_not_over_the_PAUSED_card()
    {
        var pauses = new PauseTimeline(_clock);
        var privacy = new Privacy(_clock);
        var inset = new CameraInset(new InsetPlacement(InsetCorner.TopLeft, 50));
        using var screen = new FakeScreen(CaptureArea.ForScreen(Screen1));
        using var stream = new StreamPrivacy(screen, pauses, privacy, inset);
        privacy.Add(new DesktopRect(0, 0, TestFrames.Width, TestFrames.Height), RedactionKind.Display); // all of it

        stream.Decide(_clock.Now, out bool changed);
        Assert.Equal(0, Copy(stream, timestamp: 1)[((50 * TestFrames.Width) + 50) * 4]); // no camera yet: the redaction

        var camera = new TestPicture(320, 180, fill: 0xFF);
        fixed (byte* pixels = camera.Bytes)
        {
            inset.Show((IntPtr)pixels, camera.Width, camera.Height);
        }

        stream.Decide(_clock.Now, out changed);
        Assert.True(changed); // a new camera picture: the picture has to be sent again
        DesktopRect rect = stream.Inset!.Rect;
        int middle = (((rect.Top + (rect.Height / 2)) * TestFrames.Width) + rect.Left + (rect.Width / 2)) * 4;
        Assert.Equal(0xFF, Copy(stream, timestamp: 2)[middle]);

        pauses.Begin(PauseReason.Break);
        Assert.NotNull(stream.Decide(_clock.Now, out _));
        Assert.True(Copy(stream, timestamp: 3)[middle] < 0x80, "the camera is on the PAUSED card");
    }

    [Fact]
    public void The_camera_puts_what_it_shows_in_the_inset_and_its_card_while_it_is_paused()
    {
        var privacy = new Privacy(_clock);
        var inset = new CameraInset(new InsetPlacement(InsetCorner.BottomRight, 25));
        using var camera = new FakeFrameSource("camera", kind: SourceKind.Camera);
        using (var stream = new StreamPrivacy(camera, null, privacy, inset))
        {
            stream.Decide(_clock.Now, out _);
            stream.ShowInInset();
            Assert.True(inset.Showing);
            InsetPainter painter = inset.PainterFor(1280, 720);
            painter.Refresh();
            Assert.Equal(0x80, Painted(painter, 1280, 720)); // the camera's grey picture

            privacy.PauseCamera(PauseReason.Privacy);
            Assert.Equal(PauseReason.Privacy, stream.Decide(_clock.Now, out _));
            stream.ShowInInset();
            painter.Refresh();
            Assert.True(Painted(painter, 1280, 720) < 0x40, "the inset does not show the PAUSED card");
        }

        Assert.False(inset.Showing); // the camera's stream is gone: no inset
    }

    /// <summary>The middle pixel of the inset, painted over a white picture.</summary>
    private static byte Painted(InsetPainter painter, int width, int height)
    {
        var picture = new TestPicture(width, height, fill: 0xFF);
        fixed (byte* pixels = picture.Bytes)
        {
            painter.Paint(pixels);
        }

        return picture[painter.Rect.Left + (painter.Rect.Width / 2), painter.Rect.Top + (painter.Rect.Height / 4)];
    }
    private static byte[] Copy(StreamPrivacy stream, long timestamp)
    {
        IMFSample* sample = stream.Copy(timestamp, 1);
        try
        {
            return Mf.Read(sample, (data, length) => new ReadOnlySpan<byte>(data, length).ToArray());
        }
        finally
        {
            Com.Release(sample);
        }
    }
}
