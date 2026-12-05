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
