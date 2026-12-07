using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// The cameras' parts of the state (<see cref="CameraStream.Describe(ICameraSource?, int, string?, IReadOnlyList{CameraDevice})"/>,
/// <see cref="CameraStreams.Describe"/>), each camera's place (<see cref="CameraSlot"/>), the cameras the options name, and
/// the changes refused before any is applied, without a session.
/// </summary>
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

    [Fact]
    public void Each_cameras_place_gives_its_stream_id_and_a_number_no_other_stream_has()
    {
        Assert.Equal(["camera", "camera2", "camera3", "camera4"], CameraSlot.All.Select(slot => slot.StreamId));
        Assert.Equal([100, 103, 104, 105], CameraSlot.All.Select(slot => slot.StreamNumber));
        Assert.DoesNotContain(CaptureArea.RegionNumber, CameraSlot.All.Select(slot => slot.StreamNumber));
        Assert.DoesNotContain(CaptureArea.WindowNumber, CameraSlot.All.Select(slot => slot.StreamNumber));
        Assert.Equal(default(CameraSlot), CameraSlot.First);
        Assert.Equal((CameraDevices.StreamId, CameraDevices.StreamNumber), (CameraSlot.First.StreamId, CameraSlot.First.StreamNumber));

        Assert.Equal(new CameraSlot(2), CameraSlot.FromStreamId("camera3"));
        Assert.Null(CameraSlot.FromStreamId("camera5"));
        Assert.Null(CameraSlot.FromStreamId("camera1"));
        Assert.Null(CameraSlot.FromStreamId(null));
        Assert.Equal(("the camera", "Camera 2"), (CameraSlot.First.Label, new CameraSlot(1).LabelAtStart));
        Assert.Equal("camera, camera2, camera3 or camera4", CameraSlot.ListIds());
    }

    [Fact]
    public void The_cameras_named_are_found_in_order_and_the_same_one_twice_is_refused()
    {
        Assert.Equal([Document, Webcam], CameraDevices.FindAll([Webcam, Document], ["document", "1"]));
        Assert.Empty(CameraDevices.FindAll([Webcam], []));

        ArgumentException twice = Assert.Throws<ArgumentException>(() => CameraDevices.FindAll([Webcam, Document], ["Webcam", "1"]));
        Assert.Equal("--camera names Webcam twice (as \"1\" too): a camera is captured once at most.", twice.Message);
        Assert.Throws<ArgumentException>(() => CameraDevices.FindAll([Webcam], ["Webcam", "Document"]));
    }

    [Fact]
    public void Without_any_camera_captured_the_first_is_there_switched_off_and_every_camera_is_free()
    {
        var cameras = new CameraStreams(30, (_, _, _, _) => throw new InvalidOperationException("not opened here"), () => [Webcam, Document], () => { }, () => false);

        CamerasState state = cameras.Describe([Webcam, Document]);

        Assert.Equal(CameraSlot.MaxCameras, state.Max);
        Assert.Equal([new CameraStreamState("camera", null, 30, null, null)], state.Streams);
        Assert.Equal([new CameraDeviceEntry("id-webcam", "Webcam", null), new CameraDeviceEntry("id-document", "Document camera", null)], state.Devices);
        Assert.Same(cameras.First, Assert.Single(cameras.Streams));
        Assert.Empty(cameras.Pipelines);
    }

    [Fact]
    public void A_camera_that_cannot_be_used_at_the_start_keeps_its_place_without_a_camera()
    {
        var cameras = new CameraStreams(15, (_, device, _, _) => throw new InvalidOperationException($"{device.Name} is in use"), () => [Webcam, Document], () => { }, () => false);

        cameras.Open([Webcam, Document]);

        Assert.Equal(
            [new CameraStreamState("camera", null, 15, null, "Webcam cannot be used: Webcam is in use"), new CameraStreamState("camera2", null, 15, null, "Document camera cannot be used: Document camera is in use")],
            cameras.Describe([Webcam, Document]).Streams);
        Assert.Equal("Webcam cannot be used: Webcam is in use", cameras.First.Describe([Webcam]).Problem);
        Assert.Throws<ArgumentException>(() => cameras.Open([.. Enumerable.Repeat(Webcam, CameraSlot.MaxCameras + 1)]));
    }

    [Fact]
    public void Changes_to_cameras_that_are_not_there_or_not_connected_are_refused_before_any_is_applied()
    {
        var cameras = new CameraStreams(30, (_, _, _, _) => throw new InvalidOperationException("not opened here"), () => [Webcam], () => { }, () => false);

        string Refusal(params CameraChange[] changes) => Assert.Throws<RefusedException>(() => cameras.Check(changes)).Message;
        Assert.Equal("camera2: there is no such camera; give it a device to add it.", Refusal(new CameraChange("camera2", null, 10)));
        Assert.Equal("camera2: there is no such camera; give it a device to add it.", Refusal(new CameraChange("camera2", ConfigureRequest.NoCamera, null)));
        Assert.Equal("camera2: that camera is not connected (any more).", Refusal(new CameraChange(null, "id-document", null)));
        Assert.Equal("camera3: Webcam is chosen for camera2 too; a camera can be captured in one place only.", Refusal(new CameraChange(null, "id-webcam", null), new CameraChange(null, "id-webcam", null)));
        CameraDevice[] many = [.. Enumerable.Range(1, CameraSlot.MaxCameras).Select(n => new CameraDevice($"id-{n}", $"Camera {n}", n))];
        var full = new CameraStreams(30, (_, _, _, _) => throw new InvalidOperationException("not opened here"), () => many, () => { }, () => false);
        Assert.Equal(
            $"cameras: {CameraSlot.MaxCameras} cameras are there already, the most there can be.",
            Assert.Throws<RefusedException>(() => full.Check([.. many.Select(camera => new CameraChange(null, camera.Id, null))])).Message);

        // Nothing wrong: removing what is not there, or switching off the first camera, which is off.
        cameras.Check([new CameraChange("camera3", null, null, Remove: true), new CameraChange("camera", ConfigureRequest.NoCamera, 10), new CameraChange(null, "id-webcam", null)]);
    }
}
