using System.Text.Json;
using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// The capture session on a stand-in machine (<see cref="FakeSessionHost"/>): stand-in screens and
/// cameras, but the real encoder and recorder. What a layout change, a refused request, a camera or
/// screen that fails, and shutdown do to the streams and the recording.
/// </summary>
[Collection(MediaFoundationCollection.Name)]
public sealed class CaptureSessionTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("capture-session-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [FactNeeding(Needs.MediaFoundation)]
    public void A_layout_change_rebuilds_the_streams_and_the_recording_carries_on_with_the_new_ones()
    {
        var machine = new FakeSessionHost(screens: 2);
        using (CaptureSession session = Session(machine))
        {
            session.Start();
            Assert.Equal(["screen1", "screen2"], SourceIds(session));
            WaitForFrames(machine.Screens);

            session.Configure(Configure("""{"layout":"desktop"}"""));

            Assert.Equal(["desktop"], SourceIds(session));
            Assert.Equal(ScreenLayout.Desktop, session.GetState().Layout);
            Assert.All(machine.Screens.Where(screen => screen.Id != "desktop"), screen => Assert.True(screen.IsDisposed));
            WaitForFrames(machine.Screens.Where(screen => screen.Id == "desktop"));
        }

        Assert.Equal(["take-desktop.mp4", "take-screen1.mp4", "take-screen2.mp4"], Directory.GetFiles(_directory, "*.mp4").Select(Path.GetFileName).Order());
        Assert.All(Directory.GetFiles(_directory, "*.mp4"), file => Assert.True(Mp4File.Read(file).VideoFrames > 0, file));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_layout_that_cannot_be_set_up_is_refused_and_nothing_changes()
    {
        var machine = new FakeSessionHost(screens: 2);
        using CaptureSession session = Session(machine);
        session.Start();
        machine.ScreensMissing = "Screen 2 is not connected.";

        RefusedException refusal = Assert.Throws<RefusedException>(() => session.Configure(Configure("""{"layout":"desktop","frameRate":10}""")));

        Assert.StartsWith("layout: Screen 2 is not connected.", refusal.Message);
        Assert.Equal(["screen1", "screen2"], SourceIds(session));
        Assert.Equal(ScreenLayout.Separate, session.GetState().Layout);
        Assert.Equal(15, session.GetState().Video.FrameRate); // the frame rate in the same request was not applied either
        Assert.All(machine.Screens, screen => Assert.False(screen.IsDisposed));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_camera_that_fails_is_dropped_and_the_screens_carry_on()
    {
        var machine = new FakeSessionHost(1, "Test Camera");
        using CaptureSession session = Session(machine, "--camera", "Test Camera");
        int faults = 0;
        session.Faulted += _ => Interlocked.Increment(ref faults);
        session.Start();
        Assert.Equal(["screen1", "camera"], SourceIds(session));
        FakeCamera camera = Assert.Single(machine.CamerasOpened);
        WaitForFrames([camera]);

        camera.FailWith = new InvalidOperationException("the camera was unplugged");

        Assert.True(SpinWait.SpinUntil(() => session.GetState().Camera.Selected is null, 5000), "the camera is still in the state");
        CameraState state = session.GetState().Camera;
        Assert.Contains("the camera was unplugged", state.Problem);
        Assert.Equal(["screen1"], SourceIds(session));
        Assert.True(camera.IsDisposed);
        Assert.Equal(RecordingState.Recording, session.RecordingState);

        int before = machine.Screens.Single().Captures;
        Assert.True(SpinWait.SpinUntil(() => machine.Screens.Single().Captures > before + 5, 5000), "the screen stopped being captured");
        Assert.Equal(0, faults);
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Screens_that_fail_end_the_capture_and_say_so_once()
    {
        var machine = new FakeSessionHost(screens: 2);
        using CaptureSession session = Session(machine);
        var faults = new List<Exception>();
        session.Faulted += exception =>
        {
            lock (faults)
            {
                faults.Add(exception);
            }
        };
        session.Start();
        WaitForFrames(machine.Screens);

        foreach (FakeScreen screen in machine.Screens)
        {
            screen.FailWith = new InvalidOperationException($"{screen.Id} broke");
        }

        Assert.True(SpinWait.SpinUntil(() => session.Failure is not null, 5000));
        Thread.Sleep(500); // the other screen fails too, by now
        lock (faults)
        {
            Assert.Single(faults);
            Assert.Same(session.Failure, faults[0]);
        }
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Switching_the_camera_on_while_recording_adds_its_file_and_leaves_the_screens_alone()
    {
        var machine = new FakeSessionHost(1, "Test Camera");
        using (CaptureSession session = Session(machine))
        {
            session.Start();
            WaitForFrames(machine.Screens);

            session.Configure(Configure("""{"camera":"camera-id-0"}"""));

            Assert.Equal(["screen1", "camera"], SourceIds(session));
            WaitForFrames(machine.CamerasOpened);
        }

        string[] files = [.. Directory.GetFiles(_directory, "*.mp4").Select(Path.GetFileName).Order()!];
        Assert.Equal(["take-camera.mp4", "take.mp4"], files);
        Assert.All(files, file => Assert.True(Mp4File.Read(Path.Combine(_directory, file)).VideoFrames > 0, file));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void Disposing_the_session_saves_playable_files_and_lets_go_of_every_source()
    {
        var machine = new FakeSessionHost(1, "Test Camera");
        using (CaptureSession session = Session(machine, "--camera", "Test Camera"))
        {
            session.Start();
            WaitForFrames(machine.Opened);
        }

        Assert.All(machine.Opened, source => Assert.True(source.IsDisposed, source.Id));
        string[] files = [.. Directory.GetFiles(_directory, "*.mp4").Select(Path.GetFileName).Order()!];
        Assert.Equal(["take-camera.mp4", "take-screen1.mp4"], files);
        Assert.All(files, file => Assert.True(Mp4File.Read(Path.Combine(_directory, file)).VideoFrames > 0, file));
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void The_bit_rate_and_JPEG_quality_set_from_a_viewer_apply_to_every_stream_and_to_new_ones()
    {
        var machine = new FakeSessionHost(screens: 2);
        using CaptureSession session = Session(machine);
        session.Start();
        WaitForFrames(machine.Screens);
        Assert.Null(session.GetState().Video.BitrateKbps); // automatic unless set

        session.Configure(Configure("""{"bitrateKbps":800,"jpegQuality":35}"""));

        Assert.Equal((800, 35), (session.GetState().Video.BitrateKbps, session.GetState().Video.JpegQuality));
        Assert.True(SpinWait.SpinUntil(() => session.GetState().Sources.All(source => source.BitrateKbps == 800), 10_000), "not every stream took the new bit rate");

        // A stream set up afterwards (a layout change) has them from the start.
        session.Configure(Configure("""{"layout":"desktop"}"""));
        Assert.True(SpinWait.SpinUntil(() => session.GetState().Sources.Single().BitrateKbps == 800, 10_000), "the new stream did not get the bit rate");

        session.Configure(Configure("""{"bitrateKbps":0}"""));
        Assert.Null(session.GetState().Video.BitrateKbps);
        Assert.Equal(35, session.GetState().Video.JpegQuality); // left as it was
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void The_camera_has_its_own_size_limit_and_the_screens_limit_does_not_apply_to_it()
    {
        var machine = new FakeSessionHost(1, "Test Camera");
        using CaptureSession session = Session(machine, "--camera", "Test Camera", "--max-height", "120", "--camera-max-height", "240");
        session.Start();

        SourceInfo screen = session.GetState().Sources.Single(source => source.Kind == SourceKind.Screen);
        SourceInfo camera = session.GetState().Sources.Single(source => source.Kind == SourceKind.Camera);
        Assert.Equal((212, 120), (screen.VideoWidth, screen.VideoHeight));
        Assert.Equal((426, 240), (camera.VideoWidth, camera.VideoHeight));
        Assert.Equal(240, Assert.Single(machine.CamerasOpened).MaxVideoSize.Height); // and its mode is chosen for that size
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_screen_that_stands_still_is_recorded_at_the_full_frame_rate_all_the_same()
    {
        var machine = new FakeSessionHost(screens: 1);
        using (CaptureSession session = Session(machine))
        {
            session.Start();
            FakeScreen screen = machine.Screens.Single();
            WaitForFrames([screen]);

            // Most of the recording is the same picture over and over, which is not converted again.
            screen.Still = true;
            Thread.Sleep(2000);
        }

        Mp4File file = Mp4File.Read(Path.Combine(_directory, "take.mp4"));
        Assert.InRange(file.VideoFrames / file.VideoSeconds, 13, 17); // 15 fps throughout
        Assert.True(file.VideoSeconds >= 2, $"only {file.VideoSeconds:0.0} s of video");
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void A_pause_for_PCI_keeps_every_screen_out_of_the_recording_until_it_is_resumed()
    {
        var machine = new FakeSessionHost(screens: 2);
        using CaptureSession session = Session(machine);
        session.Start();
        WaitForFrames(machine.Screens);

        session.Execute(new CommandRequest(CommandTarget.Recording, CommandAction.Pause, PauseReason.Pci));

        RecordingInfo recording = session.GetState().Recording;
        Assert.Equal((RecordingState.Paused, PauseReason.Pci), (recording.State, recording.PauseReason));

        // The streams show the PAUSED card: the screens are not read at all (one capture may have been under way).
        Thread.Sleep(200);
        int[] reads = [.. machine.Screens.Select(screen => screen.Captures)];
        Thread.Sleep(500);
        Assert.Equal(reads, machine.Screens.Select(screen => screen.Captures));

        session.Execute(new CommandRequest(CommandTarget.Recording, CommandAction.Resume));
        Assert.Null(session.GetState().Recording.PauseReason);
        WaitForFrames(machine.Screens);
    }

    /// <summary>A session on the stand-in machine: no server, no audio, recording from the start to the test's folder at 15 fps.</summary>
    private CaptureSession Session(FakeSessionHost machine, params string[] extra)
    {
        string config = Path.Combine(_directory, "capture.json");
        File.WriteAllText(config, "{}");
        Options options = Options.Load([
            "--config", config, "--no-server", "--no-audio", "--stats", "0", "--fps", "15", "--camera-fps", "15",
            "--output-dir", _directory, "-o", "take.mp4", "--encoder", "software", .. extra]);
        CameraDevice? camera = options.CameraSelector is { } name ? machine.Cameras.Single(device => device.Name == name) : null;
        return new CaptureSession(options, machine.Displays, [], camera, machine.Host);
    }

    private static string[] SourceIds(CaptureSession session) => [.. session.GetState().Sources.Select(source => source.Id)];

    private static ConfigureRequest Configure(string json) => ConfigureRequest.Parse(JsonDocument.Parse(json).RootElement);

    /// <summary>Waits until each source has been captured a few times: frames are on their way to the files.</summary>
    private static void WaitForFrames(IEnumerable<FakeFrameSource> sources)
    {
        foreach (FakeFrameSource source in sources)
        {
            int before = source.Captures;
            Assert.True(SpinWait.SpinUntil(() => source.Captures >= before + 10, 10_000), $"{source.Id} is not being captured");
        }
    }
}
