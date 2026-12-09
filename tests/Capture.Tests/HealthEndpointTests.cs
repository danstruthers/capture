using System.Net;
using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>What GET /health and GET /metrics say (<see cref="HealthEndpoint"/>), and who may ask.</summary>
public sealed class HealthEndpointTests
{
    private const long Plenty = 100L << 30;

    private readonly FakeRemoteControl _status = new();

    [Fact]
    public void All_well_is_ok_with_no_problems()
    {
        HealthReport health = HealthEndpoint.Health(_status, _ => Plenty);

        Assert.Equal("ok", health.Status);
        Assert.Empty(health.Problems);
        Assert.Equal(RecordingState.Stopped, health.Recording);
        Assert.Equal(Plenty, health.FreeBytes);
    }

    [Fact]
    public void A_stream_that_cannot_be_captured_a_stopped_recording_and_little_room_are_problems()
    {
        StateMessage state = _status.State;
        SourceInfo screen = new("screen1", 1, SourceKind.Screen, "Screen 1", [1], true, 0, 0, 640, 360, 640, 360, 15, 1000, true, 1, "DXGI", "x", false, "the PC is locked");
        _status.State = state with
        {
            Recording = state.Recording with { Problem = "The disk is full." },
            Sources = [screen],
        };

        HealthReport health = HealthEndpoint.Health(_status, _ => 100L << 20);

        Assert.Equal("problem", health.Status);
        Assert.Equal(["recording: The disk is full.", "screen1: the PC is locked", "only 100 MB free where the recordings go"], health.Problems);
    }

    [Fact]
    public void Each_cameras_problem_is_a_problem_once_named_by_its_stream()
    {
        StateMessage state = _status.State;
        SourceInfo camera = new("camera", 100, SourceKind.Camera, "Webcam", [], false, 0, 0, 640, 360, 640, 360, 15, 1000, true, 1, "camera", "x", false, "Webcam is in use by another program");
        _status.State = state with
        {
            Sources = [camera],
            Cameras = new CamerasState(
                CameraSlot.MaxCameras,
                [
                    new CameraStreamState("camera", "id-webcam", 15, "NV12 640x360 at 15 fps", "Webcam is in use by another program"),
                    new CameraStreamState("camera2", null, 15, null, "Document camera stopped: it was unplugged"),
                    new CameraStreamState("camera3", null, 15, null, null),
                ],
                []),
        };

        HealthReport health = HealthEndpoint.Health(_status, _ => Plenty);

        Assert.Equal(["camera: Webcam is in use by another program", "camera2: Document camera stopped: it was unplugged"], health.Problems);
    }

    [Fact]
    public void The_metrics_are_in_the_prometheus_format_with_each_stream_labelled()
    {
        _status.VideoStats = [("screen1", new VideoStats { FramesCaptured = 120, FramesUnchanged = 100, KeyFrames = 4, GpuFrames = 15, GpuPath = true, Vp8Encoding = true }), ("screen2", new VideoStats { LiveEncoding = true })];

        string metrics = HealthEndpoint.Metrics(_status, _ => Plenty);

        Assert.Contains("# TYPE capture_frames_captured_total counter\ncapture_frames_captured_total{stream=\"screen1\"} 120\n", metrics);
        Assert.Contains("capture_frames_unchanged_total{stream=\"screen1\"} 100\n", metrics);
        Assert.Contains("# TYPE capture_live_encoder gauge\ncapture_live_encoder{stream=\"screen1\"} 0\ncapture_live_encoder{stream=\"screen2\"} 1\n", metrics);
        Assert.Contains("# TYPE capture_vp8_encoder gauge\ncapture_vp8_encoder{stream=\"screen1\"} 1\ncapture_vp8_encoder{stream=\"screen2\"} 0\n", metrics);
        Assert.Contains("# TYPE capture_gpu_path gauge\ncapture_gpu_path{stream=\"screen1\"} 1\ncapture_gpu_path{stream=\"screen2\"} 0\n", metrics);
        Assert.Contains("capture_frames_gpu_path_total{stream=\"screen1\"} 15\n", metrics);
        Assert.Contains("capture_recording{state=\"stopped\"} 1\n", metrics);
        Assert.Contains($"capture_free_bytes {Plenty}\n", metrics);
        Assert.Contains("capture_problems 0\n", metrics);
    }

    [Fact]
    public void Recordings_waiting_long_to_be_moved_off_the_pc_are_a_problem_and_the_backlog_is_measured()
    {
        Assert.Null(HealthEndpoint.Health(_status, _ => Plenty).Offload); // without --copy-to

        _status.Offload = new OffloadStatus(@"\\fileserver\recordings", OffloadMode.Move, 2, TimeSpan.FromMinutes(20), 12, null);
        HealthReport waiting = HealthEndpoint.Health(_status, _ => Plenty);
        Assert.Equal("ok", waiting.Status); // a short wait is how it goes
        Assert.Equal(new OffloadReport(@"\\fileserver\recordings", OffloadMode.Move, 2, 1200, 12, null), waiting.Offload);

        _status.Offload = new OffloadStatus(@"\\fileserver\recordings", OffloadMode.Move, 3, TimeSpan.FromMinutes(95), 12, @"\\fileserver\recordings cannot be reached: The network path was not found.");
        HealthReport stuck = HealthEndpoint.Health(_status, _ => Plenty);
        Assert.Equal("problem", stuck.Status);
        Assert.Equal(
            [@"3 finished recordings not yet moved to \\fileserver\recordings, the oldest waiting 1 h 35 min: \\fileserver\recordings cannot be reached: The network path was not found."],
            stuck.Problems);

        string json = ViewerProtocol.Serialize(stuck);
        Assert.Contains("\"offload\":{\"destination\":\"\\\\\\\\fileserver\\\\recordings\",\"mode\":\"move\",\"waiting\":3,\"oldestWaitSeconds\":5700,\"offloaded\":12,", json);

        string metrics = HealthEndpoint.Metrics(_status, _ => Plenty);
        Assert.Contains("# TYPE capture_offload_waiting gauge\ncapture_offload_waiting 3\n", metrics);
        Assert.Contains("capture_offload_oldest_wait_seconds 5700\n", metrics);
        Assert.Contains("# TYPE capture_offloaded_total counter\ncapture_offloaded_total 12\n", metrics);
        Assert.Contains("capture_problems 1\n", metrics);
    }

    [Fact]
    public void The_status_needs_the_token_but_not_remote_control()
    {
        var settings = new StreamSettings(IPAddress.Loopback, 8081, [], null, H264Profile.Baseline, RemoteControl: false, Token: "a-test-token-0123");

        Assert.Null(ViewerAccess.Refusal("the status", ViewerAccess.IdentityOf("a-test-token-0123", settings), null, "localhost:8081", settings, needsControl: false));
        Assert.NotNull(ViewerAccess.Refusal("the status", ViewerAccess.IdentityOf(null, settings), null, "localhost:8081", settings, needsControl: false));
        Assert.NotNull(ViewerAccess.Refusal("control requests", ViewerAccess.IdentityOf("a-test-token-0123", settings), null, "localhost:8081", settings));
    }

    [Fact]
    public void The_view_only_token_reads_the_status_too()
    {
        var settings = new StreamSettings(IPAddress.Loopback, 8081, [], null, H264Profile.Baseline, RemoteControl: true, Token: "a-test-token-0123", ViewToken: "a-view-token-4567");

        Assert.Null(ViewerAccess.Refusal("the status", ViewerAccess.IdentityOf("a-view-token-4567", settings), null, "localhost:8081", settings, needsControl: false));
        Assert.Null(ViewerAccess.Refusal("the status", ViewerAccess.IdentityOf("a-test-token-0123", settings), null, "localhost:8081", settings, needsControl: false));
        Assert.NotNull(ViewerAccess.Refusal("the status", ViewerAccess.IdentityOf("another-token-890", settings), null, "localhost:8081", settings, needsControl: false));
    }
}
