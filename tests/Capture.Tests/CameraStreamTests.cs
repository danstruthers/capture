using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>The camera's part of the state (<see cref="CameraStream.Describe(ICameraSource?, int, string?, IReadOnlyList{CameraDevice})"/>), made without a session.</summary>
public sealed class CameraStreamTests
{
    private static readonly CameraDevice Webcam = new("id-webcam", "Webcam", 1);
    private static readonly CameraDevice Document = new("id-document", "Document camera", 2);

    [Fact]
    public void The_camera_captured_is_marked_among_those_connected_with_its_mode_and_its_problem()
    {
        using var capturer = new FakeCamera(Document, (1280, 720)) { Problem = "Document camera is in use by another program" };

        CameraState state = CameraStream.Describe(capturer, 15, problem: "an old problem", [Webcam, Document]);

        Assert.Equal("id-document", state.Selected);
        Assert.Equal(15, state.FrameRate);
        Assert.Equal(FakeCamera.OnlyMode.ToString(), state.Mode);
        Assert.Equal("Document camera is in use by another program", state.Problem); // the camera's own, not why there was none
        Assert.Equal([("id-webcam", false), ("id-document", true)], state.Devices.Select(entry => (entry.Id, entry.Selected)));
    }

    [Fact]
    public void A_camera_unplugged_while_captured_is_still_listed_as_the_one_chosen()
    {
        using var capturer = new FakeCamera(Document, (1280, 720));

        CameraState state = CameraStream.Describe(capturer, 30, problem: null, [Webcam]);

        Assert.Equal([("id-webcam", false), ("id-document", true)], state.Devices.Select(entry => (entry.Id, entry.Selected)));
    }

    [Fact]
    public void Without_a_camera_the_state_says_why_there_is_none()
    {
        CameraState state = CameraStream.Describe(null, 30, problem: "Webcam stopped: it was unplugged", [Webcam]);

        Assert.Null(state.Selected);
        Assert.Null(state.Mode);
        Assert.Equal("Webcam stopped: it was unplugged", state.Problem);
        Assert.Equal([("id-webcam", false)], state.Devices.Select(entry => (entry.Id, entry.Selected)));
    }
}
